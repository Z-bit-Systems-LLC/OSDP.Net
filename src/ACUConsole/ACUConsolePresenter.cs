
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ACUConsole.Configuration;
using ACUConsole.Model;
using ACUConsole.Tracing;
using log4net;
using log4net.Config;
using Microsoft.Extensions.Logging;
using OSDP.Net;
using OSDP.Net.Connections;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Pairing;
using OSDP.Net.PanelCommands.DeviceDiscover;
using OSDP.Net.Tracing;
using System.Security.Cryptography;
using CommunicationConfiguration = OSDP.Net.Model.CommandData.CommunicationConfiguration;
using ManufacturerSpecific = OSDP.Net.Model.CommandData.ManufacturerSpecific;

namespace ACUConsole
{
    /// <summary>
    /// Presenter class that manages the ACU Console business logic and device interactions
    /// </summary>
    public class ACUConsolePresenter : IACUConsolePresenter
    {
        private const string SingleFileRepositoryName = "ACUConsole";

        private ControlPanel _controlPanel;
        private ILoggerFactory _loggerFactory;
        private readonly List<ACUEvent> _messageHistory = new();
        private readonly object _messageLock = new();
        private readonly ConcurrentDictionary<byte, ControlPanel.NakReplyEventArgs> _lastNak = new();
        
        private Guid _connectionId = Guid.Empty;
        private Settings _settings;
        private string _lastConfigFilePath;
        private string _lastOsdpConfigFilePath;
        private string _currentConfigFilePath;
        private ACUPacketCaptureTracer _packetCaptureTracer;

        // Events
        public event EventHandler<ACUEvent> MessageReceived;
        public event EventHandler<string> StatusChanged;
        public event EventHandler<ConnectionStatusChangedEventArgs> ConnectionStatusChanged;
        public event EventHandler<Exception> ErrorOccurred;

        // Properties
        public bool IsConnected => _connectionId != Guid.Empty;
        public Guid ConnectionId => _connectionId;
        public IReadOnlyList<ACUEvent> MessageHistory
        {
            get
            {
                lock (_messageLock)
                {
                    return _messageHistory.ToList().AsReadOnly();
                }
            }
        }
        public Settings Settings => _settings;
        public string CurrentConfigFilePath => _currentConfigFilePath;

        public ACUConsolePresenter()
        {
            InitializeLogging();
            InitializePaths();
            InitializeControlPanel();
            LoadSettings();
        }


        private void InitializeLogging()
        {
            // Check if we're running in a single-file deployment
            var entryAssembly = Assembly.GetEntryAssembly();
#pragma warning disable IL3000 // Deliberately checking Location to detect single-file deployment
            var isSingleFile = string.IsNullOrEmpty(entryAssembly?.Location);
#pragma warning restore IL3000

            if (!isSingleFile)
            {
                // Only configure log4net for regular deployment
                ConfigureLog4Net();
                _loggerFactory = new LoggerFactory();
                _loggerFactory.AddLog4Net();
            }
            else
            {
                // apache.log4net.Extensions.Logging's AddLog4Net() reads Assembly.CodeBase to
                // locate log4net.config, which throws "CodeBase is not supported on assemblies
                // loaded from a single-file bundle". Configure the repository programmatically and
                // bridge it with a custom provider that never touches CodeBase.
                var repository = ConfigureLog4NetForSingleFile();
                _loggerFactory = new LoggerFactory();
                if (repository != null)
                {
                    _loggerFactory.AddProvider(new Log4NetLoggerProvider(repository));
                }
            }
        }

        private void ConfigureLog4Net()
        {
            // Standard configuration for regular (non single-file) deployment.
            var repository = LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly());

            var configFile = new FileInfo("log4net.config");
            if (configFile.Exists)
            {
                try
                {
                    XmlConfigurator.Configure(repository, configFile);
                }
                catch
                {
                    // Fallback to programmatic configuration if file loading fails
                    ConfigureLog4NetProgrammatically(repository);
                }
            }
            else
            {
                // Fallback to programmatic configuration
                ConfigureLog4NetProgrammatically(repository);
            }
        }

        private log4net.Repository.ILoggerRepository ConfigureLog4NetForSingleFile()
        {
            try
            {
                // Create a named repository (avoids the assembly CodeBase lookup the default
                // selector performs) and configure it without the XML configurator.
                log4net.Repository.ILoggerRepository repository;
                try
                {
                    repository = LogManager.CreateRepository(
                        SingleFileRepositoryName, typeof(log4net.Repository.Hierarchy.Hierarchy));
                }
                catch (log4net.Core.LogException)
                {
                    // Repository already exists (e.g. logging was re-initialized) - reuse it.
                    repository = LogManager.GetRepository(SingleFileRepositoryName);
                }

                ConfigureLog4NetProgrammatically(repository);
                return repository;
            }
            catch
            {
                // If logging can't be initialized in single-file mode, continue without it
                // rather than crashing the application.
                Console.WriteLine("Warning: Could not initialize logging in single-file mode");
                return null;
            }
        }

        private void ConfigureLog4NetProgrammatically(log4net.Repository.ILoggerRepository repository)
        {
            // Create an appender programmatically to match log4net.config
            var appender = new CustomAppender
            {
                Layout = new log4net.Layout.PatternLayout("%date | %thread | %-5level | %logger | %message%newline")
            };
            appender.ActivateOptions();

            // Configure root logger
            var rootLogger = ((log4net.Repository.Hierarchy.Hierarchy)repository).Root;
            rootLogger.Level = log4net.Core.Level.All;
            rootLogger.AddAppender(appender);

            // Mark the repository as configured
            ((log4net.Repository.Hierarchy.Hierarchy)repository).Configured = true;
            
            // Set up custom appender to redirect log messages
            CustomAppender.MessageHandler = AddLogMessage;
        }

        private void InitializePaths()
        {
            // Use AppContext.BaseDirectory for single-file deployment compatibility
            var baseDirectory = GetBaseDirectory();
            _lastConfigFilePath = Path.Combine(baseDirectory, "appsettings.config");
            _lastOsdpConfigFilePath = baseDirectory;
        }

        private string GetBaseDirectory()
        {
            // Check if we're running in a single-file deployment
            var entryAssembly = Assembly.GetEntryAssembly();
#pragma warning disable IL3000 // Deliberately checking Location to detect single-file deployment
            var isSingleFile = string.IsNullOrEmpty(entryAssembly?.Location);
#pragma warning restore IL3000

            if (isSingleFile)
            {
                // For single-file deployment, use AppContext.BaseDirectory
                return AppContext.BaseDirectory;
            }
            else
            {
                // For regular deployment, use current directory
                return Environment.CurrentDirectory;
            }
        }

        private void InitializeControlPanel()
        {
            _controlPanel = new ControlPanel(_loggerFactory);
            RegisterControlPanelEvents();
        }

        private void LoadSettings()
        {
            try
            {
                var baseDirectory = GetBaseDirectory();
                var configPath = Path.Combine(baseDirectory, "appsettings.config");

                if (File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath);
                    _settings = JsonSerializer.Deserialize<Settings>(json) ?? GetDefaultSettings();
                    _currentConfigFilePath = configPath;
                }
                else
                {
                    // Use default settings for single-file deployment or missing config
                    _settings = GetDefaultSettings();
                    _currentConfigFilePath = configPath;
                }
            }
            catch
            {
                _settings = GetDefaultSettings();
                _currentConfigFilePath = Path.Combine(GetBaseDirectory(), "appsettings.config");
            }
        }

        private static Settings GetDefaultSettings()
        {
            return new Settings
            {
                SerialConnectionSettings = new SerialConnectionSettings
                {
                    PortName = "COM4",
                    BaudRate = 9600,
                    ReplyTimeout = 200
                },
                TcpServerConnectionSettings = new TcpServerConnectionSettings
                {
                    PortNumber = 5000,
                    BaudRate = 9600,
                    ReplyTimeout = 200
                },
                TcpClientConnectionSettings = new TcpClientConnectionSettings
                {
                    Host = "",
                    PortNumber = 5000,
                    BaudRate = 9600,
                    ReplyTimeout = 200
                },
                Devices =
                [
                    new DeviceSetting
                    {
                        Name = "Secure",
                        Address = 0,
                        UseSecureChannel = true,
                        UseCrc = true,
                        SecureChannelKey = DeviceSetting.DefaultKey
                    }
                ],
                PollingInterval = 200,
                LastFileTransferDirectory = null,
                IsTracing = false
            };
        }

        private void RegisterControlPanelEvents()
        {
            _controlPanel.ConnectionStatusChanged += OnConnectionStatusChanged;
            _controlPanel.NakReplyReceived += OnNakReplyReceived;
            _controlPanel.LocalStatusReportReplyReceived += OnLocalStatusReportReplyReceived;
            _controlPanel.InputStatusReportReplyReceived += OnInputStatusReportReplyReceived;
            _controlPanel.OutputStatusReportReplyReceived += OnOutputStatusReportReplyReceived;
            _controlPanel.ReaderStatusReportReplyReceived += OnReaderStatusReportReplyReceived;
            _controlPanel.RawCardDataReplyReceived += OnRawCardDataReplyReceived;
            _controlPanel.KeypadReplyReceived += OnKeypadReplyReceived;
        }

        // Connection Methods
        public async Task StartSerialConnection(string portName, int baudRate, int replyTimeout)
        {
            var connection = new SerialPortOsdpConnection(portName, baudRate)
            {
                ReplyTimeout = TimeSpan.FromMilliseconds(replyTimeout)
            };
            
            await StartConnection(connection);
            
            _settings.SerialConnectionSettings.PortName = portName;
            _settings.SerialConnectionSettings.BaudRate = baudRate;
            _settings.SerialConnectionSettings.ReplyTimeout = replyTimeout;
        }

        public async Task StartTcpServerConnection(int portNumber, int baudRate, int replyTimeout)
        {
            var connection = new TcpServerOsdpConnection(portNumber, baudRate, _loggerFactory)
            {
                ReplyTimeout = TimeSpan.FromMilliseconds(replyTimeout)
            };
            
            await StartConnection(connection);
            
            _settings.TcpServerConnectionSettings.PortNumber = portNumber;
            _settings.TcpServerConnectionSettings.BaudRate = baudRate;
            _settings.TcpServerConnectionSettings.ReplyTimeout = replyTimeout;
        }

        public async Task StartTcpClientConnection(string host, int portNumber, int baudRate, int replyTimeout)
        {
            var connection = new TcpClientOsdpConnection(host, portNumber, baudRate);
            
            await StartConnection(connection);
            
            _settings.TcpClientConnectionSettings.Host = host;
            _settings.TcpClientConnectionSettings.PortNumber = portNumber;
            _settings.TcpClientConnectionSettings.BaudRate = baudRate;
            _settings.TcpClientConnectionSettings.ReplyTimeout = replyTimeout;
        }

        public async Task StopConnection()
        {
            _connectionId = Guid.Empty;
            await _controlPanel.Shutdown();

            if (_packetCaptureTracer != null)
            {
                _packetCaptureTracer.Dispose();
                _packetCaptureTracer = null;
            }

            AddLogMessage("Connection stopped");
        }

        private async Task StartConnection(IOsdpConnection osdpConnection)
        {
            _lastNak.Clear();

            if (_connectionId != Guid.Empty)
            {
                await _controlPanel.Shutdown();
                _packetCaptureTracer?.Dispose();
                _packetCaptureTracer = null;
            }

            Action<TraceEntry> tracer = _ => { };
            if (_settings.IsTracing)
            {
                var captureKey = _settings.Devices.FirstOrDefault()?.SecureChannelKey;
                _packetCaptureTracer = new ACUPacketCaptureTracer(captureKey);
                tracer = _packetCaptureTracer.Trace;
            }

            _connectionId = _controlPanel.StartConnection(osdpConnection,
                TimeSpan.FromMilliseconds(_settings.PollingInterval),
                tracer);

            foreach (var device in _settings.Devices)
            {
                _controlPanel.AddDevice(_connectionId, device.Address, device.UseCrc,
                    device.UseSecureChannel, device.SecureChannelKey, device.SecureChannelVersion);
            }

            AddLogMessage($"Connection started with ID: {_connectionId}");
        }

        // Device Management Methods
        public void AddDevice(string name, byte address, bool useCrc, bool useSecureChannel,
            byte[] secureChannelKey, SecureChannelVersion secureChannelVersion)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Start a connection before adding devices.");
            }

            var existingDevice = _settings.Devices.FirstOrDefault(device => device.Address == address);
            if (existingDevice != null)
            {
                throw new InvalidOperationException(
                    $"Device '{existingDevice.Name}' already exists at address {address}. Use Devices > Edit to change it.");
            }

            _lastNak.TryRemove(address, out _);
            _controlPanel.AddDevice(_connectionId, address, useCrc, useSecureChannel, secureChannelKey,
                secureChannelVersion);

            _settings.Devices.Add(new DeviceSetting
            {
                Address = address,
                Name = name,
                UseSecureChannel = useSecureChannel,
                UseCrc = useCrc,
                SecureChannelKey = secureChannelKey,
                SecureChannelVersion = secureChannelVersion
            });

            AddLogMessage($"Device '{name}' added at address {address}");
        }

        /// <summary>
        /// Performs an asymmetric pairing exchange with the device at the given address to establish
        /// a 32-byte OSDP 3 key out-of-band, then re-adds the device secured under OSDP 3 with that key.
        /// </summary>
        public async Task PairDevice(byte address, IProgress<PairingProgress> progress = null)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Start a connection before pairing devices.");
            }

            var device = _settings.Devices.FirstOrDefault(d => d.Address == address);
            var name = device?.Name ?? $"Device {address}";
            var useCrc = device?.UseCrc ?? true;

            // Pairing runs in cleartext. Only re-add the device if it is currently configured for a
            // secure channel; re-adding drops and re-syncs the link, so avoid it when the device is
            // already communicating in the clear (the normal pairing precondition).
            if (device is { UseSecureChannel: true })
            {
                _controlPanel.AddDevice(_connectionId, address, useCrc, false);
            }

            AddLogMessage($"Pairing with device at address {address}...");

            var result = await _controlPanel.PairDevice(_connectionId, address, BuildAcuPairingConfiguration(),
                progress: progress);

            var thumbprint = BitConverter.ToString(result.PeerCertificate.Thumbprint).Replace("-", string.Empty);
            AddLogMessage($"Paired with {result.PeerIdentity}. Certificate thumbprint: {thumbprint}");

            if (device == null)
            {
                // A device we have never seen before; default to CRC as new devices do.
                device = new DeviceSetting { Address = address, Name = name, UseCrc = true };
                _settings.Devices.Add(device);
            }

            device.SecureChannelKey = result.Scbk;
            device.UseSecureChannel = true;
            device.SecureChannelVersion = SecureChannelVersion.OSDP3;
            SaveConfiguration();

            // The PD activates the derived key on its running channel as soon as it sends the pairing
            // Result, so by the time we have the result here the PD is already expecting OSDP 3 with the
            // paired key. Switch to OSDP 3 immediately — the handshake establishes deterministically. Grant
            // a short fast-connect window so the handshake runs at poll speed instead of the one-second
            // offline back-off; the PD was just talking to us, so there is no reason to throttle.
            _controlPanel.AddDevice(_connectionId, address, useCrc, true, result.Scbk, SecureChannelVersion.OSDP3,
                skipConnectBackoff: TimeSpan.FromSeconds(3));
            AddLogMessage($"Device '{name}' now using OSDP 3 with the paired key.");
        }

        private static PairingConfiguration BuildAcuPairingConfiguration()
        {
            // The demonstration CA is reproducible so a demo ACU and PD trust each other out of the box.
            var ca = CertificateAuthority.Demo();
            var acuSeed = SHA256.HashData(Encoding.UTF8.GetBytes("OSDP-DEMO-ACU-SEED"));
            var identity = new DeviceIdentity("OSDP ACU Console", "ACU", "ACU-0001");
            var credentials = PairingCredentials.Generate(identity, ca, acuSeed);
            return new PairingConfiguration(credentials, PairingTrustAnchor.FromCa(ca));
        }

        public void UpdateDevice(byte originalAddress, string name, byte address, bool useCrc, bool useSecureChannel,
            byte[] secureChannelKey, SecureChannelVersion secureChannelVersion)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Start a connection before editing devices.");
            }

            var device = _settings.Devices.FirstOrDefault(d => d.Address == originalAddress)
                         ?? throw new InvalidOperationException($"No device exists at address {originalAddress}.");

            if (address != originalAddress)
            {
                var conflictingDevice = _settings.Devices.FirstOrDefault(d => d.Address == address);
                if (conflictingDevice != null)
                {
                    throw new InvalidOperationException(
                        $"Device '{conflictingDevice.Name}' already exists at address {address}.");
                }

                _controlPanel.RemoveDevice(_connectionId, originalAddress);
                _lastNak.TryRemove(originalAddress, out _);
            }

            // Re-adding replaces the device on the bus, so new CRC and secure channel settings take effect
            _lastNak.TryRemove(address, out _);
            _controlPanel.AddDevice(_connectionId, address, useCrc, useSecureChannel, secureChannelKey,
                secureChannelVersion);

            device.Name = name;
            device.Address = address;
            device.UseCrc = useCrc;
            device.UseSecureChannel = useSecureChannel;
            device.SecureChannelKey = secureChannelKey;
            device.SecureChannelVersion = secureChannelVersion;

            AddLogMessage($"Device '{name}' updated at address {address}");
        }

        public void RemoveDevice(byte address)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Start a connection before removing devices.");
            }

            var removedDevice = _settings.Devices.FirstOrDefault(d => d.Address == address);
            if (removedDevice != null)
            {
                _controlPanel.RemoveDevice(_connectionId, address);
                _lastNak.TryRemove(address, out _);
                _settings.Devices.Remove(removedDevice);
                AddLogMessage($"Device '{removedDevice.Name}' removed from address {address}");
            }
        }

        public async Task<string> DiscoverDevice(string portName, int pingTimeout, int reconnectDelay, CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await _controlPanel.DiscoverDevice(
                    SerialPortOsdpConnection.EnumBaudRates(portName),
                    new DiscoveryOptions
                    {
                        ProgressCallback = OnDiscoveryProgress,
                        ResponseTimeout = TimeSpan.FromMilliseconds(pingTimeout),
                        CancellationToken = cancellationToken,
                        ReconnectDelay = TimeSpan.FromMilliseconds(reconnectDelay),
                    }.WithDefaultTracer(_settings.IsTracing));

                var resultMessage = result != null
                    ? $"Device discovered successfully:\n{result}"
                    : "Device was not found";
                
                AddLogMessage(resultMessage);
                return resultMessage;
            }
            catch (OperationCanceledException)
            {
                AddLogMessage("Device discovery cancelled");
                return "Device discovery cancelled";
            }
            catch (Exception ex)
            {
                AddLogMessage($"Device Discovery Error:\n{ex}");
                throw;
            }
        }

        // Command Methods - Individual command implementations
        public async Task SendACUReceiveSize(byte address, byte maximumReceiveSize)
        {
            await ExecuteCommand("ACU Receive Size", address,
                () => _controlPanel.ACUReceiveSize(_connectionId, address, maximumReceiveSize));
        }

        public async Task<OSDP.Net.Model.ReplyData.DeviceCapabilities> SendDeviceCapabilities(byte address)
        {
            return await ExecuteCommand("Device capabilities", address,
                () => _controlPanel.DeviceCapabilities(_connectionId, address));
        }

        public async Task SendIdReport(byte address)
        {
            await ExecuteCommand("ID report", address,
                () => _controlPanel.IdReport(_connectionId, address));
        }

        public async Task<ExtendedDeviceIdentification> SendExtendedIdReport(byte address)
        {
            return await ExecuteCommand("Extended ID report", address,
                () => _controlPanel.ExtendedIdReport(_connectionId, address,
                    TimeSpan.FromSeconds(30), CancellationToken.None));
        }

        public async Task SendInputStatus(byte address)
        {
            await ExecuteCommand("Input status", address, 
                () => _controlPanel.InputStatus(_connectionId, address));
        }

        public async Task SendLocalStatus(byte address)
        {
            await ExecuteCommand("Local Status", address, 
                () => _controlPanel.LocalStatus(_connectionId, address));
        }

        public async Task SendOutputStatus(byte address)
        {
            await ExecuteCommand("Output status", address, 
                () => _controlPanel.OutputStatus(_connectionId, address));
        }

        public async Task SendReaderStatus(byte address)
        {
            await ExecuteCommand("Reader status", address, 
                () => _controlPanel.ReaderStatus(_connectionId, address));
        }

        public async Task SendCommunicationConfiguration(byte address, byte newAddress, int newBaudRate)
        {
            var config = new CommunicationConfiguration(newAddress, newBaudRate);
            await ExecuteCommand("Communication Configuration", address, 
                () => _controlPanel.CommunicationConfiguration(_connectionId, address, config));
            
            // Handle device address change
            var device = _settings.Devices.FirstOrDefault(d => d.Address == address);
            if (device != null)
            {
                _controlPanel.RemoveDevice(_connectionId, address);
                _lastNak.TryRemove(address, out _);
                
                device.Address = newAddress;
                _controlPanel.AddDevice(_connectionId, device.Address, device.UseCrc, 
                    device.UseSecureChannel, device.SecureChannelKey);
            }
        }

        public async Task SendOutputControl(byte address, byte outputNumber, bool activate)
        {
            var outputControls = new OutputControls([
                new OutputControl(outputNumber, activate
                    ? OutputControlCode.PermanentStateOnAbortTimedOperation
                    : OutputControlCode.PermanentStateOffAbortTimedOperation, 0)
            ]);
            
            await ExecuteCommand("Output Control Command", address, 
                () => _controlPanel.OutputControl(_connectionId, address, outputControls));
        }

        public async Task SendReaderLedControl(Model.DialogInputs.ReaderLedControlInput input)
        {
            var ledControls = new ReaderLedControls([
                new ReaderLedControl(
                    input.ReaderNumber,
                    input.LedNumber,
                    input.TemporaryMode,
                    input.TemporaryOnTime,
                    input.TemporaryOffTime,
                    (LedColor)input.TemporaryOnColor,
                    (LedColor)input.TemporaryOffColor,
                    input.TemporaryTimer,
                    input.PermanentMode,
                    input.PermanentOnTime,
                    input.PermanentOffTime,
                    (LedColor)input.PermanentOnColor,
                    (LedColor)input.PermanentOffColor)
            ]);

            await ExecuteCommand("Reader LED Control Command", input.DeviceAddress,
                () => _controlPanel.ReaderLedControl(_connectionId, input.DeviceAddress, ledControls));
        }

        public async Task SendReaderBuzzerControl(Model.DialogInputs.ReaderBuzzerControlInput input)
        {
            var buzzerControl = new ReaderBuzzerControl(
                input.ReaderNumber,
                input.ToneCode,
                input.OnTime,
                input.OffTime,
                input.Count);

            await ExecuteCommand("Reader Buzzer Control Command", input.DeviceAddress,
                () => _controlPanel.ReaderBuzzerControl(_connectionId, input.DeviceAddress, buzzerControl));
        }

        public async Task SendReaderTextOutput(Model.DialogInputs.ReaderTextOutputInput input)
        {
            var textOutput = new ReaderTextOutput(
                input.ReaderNumber,
                input.TextCommand,
                input.TemporaryTextTime,
                input.Row,
                input.Column,
                input.Text);
            await ExecuteCommand("Reader Text Output Command", input.DeviceAddress,
                () => _controlPanel.ReaderTextOutput(_connectionId, input.DeviceAddress, textOutput));
        }

        public async Task SendManufacturerSpecific(byte address, byte[] vendorCode, byte[] data)
        {
            var manufacturerSpecific = new ManufacturerSpecific(vendorCode, data);
            await ExecuteCommand("Manufacturer Specific Command", address, 
                () => _controlPanel.ManufacturerSpecificCommand(_connectionId, address, manufacturerSpecific));
        }

        public async Task SendEncryptionKeySet(byte address, byte[] key)
        {
            // An OSDP 3 device takes an AES-256 SCBK (KeyType 0x02 per the OSDP 3 Annex), an OSDP 2 device an
            // AES-128 SCBK (KeyType 0x01). The control panel turns down a key of the wrong length.
            var device = _settings.Devices.FirstOrDefault(d => d.Address == address);
            var keyType = device?.SecureChannelVersion == SecureChannelVersion.OSDP3
                ? KeyType.SecureChannelBaseKeyAes256
                : KeyType.SecureChannelBaseKey;
            var keyConfig = new EncryptionKeyConfiguration(keyType, key);
            var result = await ExecuteCommand("Encryption Key Configuration", address,
                () => _controlPanel.EncryptionKeySet(_connectionId, address, keyConfig));

            if (result)
            {
                _lastNak.TryRemove(address, out _);
                if (device != null)
                {
                    // On a secure channel the control panel starts a new session with the new key itself. A
                    // device keyed over a clear connection is moved onto the secure channel here.
                    bool wasUsingSecureChannel = device.UseSecureChannel;
                    device.UseSecureChannel = true;
                    device.SecureChannelKey = key;
                    if (!wasUsingSecureChannel)
                    {
                        _controlPanel.AddDevice(_connectionId, device.Address, device.UseCrc,
                            device.UseSecureChannel, device.SecureChannelKey, device.SecureChannelVersion);
                    }
                }
            }
        }

        public async Task SendBiometricRead(byte address, byte readerNumber, byte type, byte format, byte quality)
        {
            var biometricData = new BiometricReadData(readerNumber, (BiometricType)type, (BiometricFormat)format, quality);
            var result = await ExecuteCommandWithTimeout("Biometric Read Command", address, 
                () => _controlPanel.ScanAndSendBiometricData(_connectionId, address, biometricData, 
                    TimeSpan.FromSeconds(30), CancellationToken.None));
            
            if (result.TemplateData.Length > 0)
            {
                await File.WriteAllBytesAsync("BioReadTemplate", result.TemplateData);
            }
        }

        public async Task SendBiometricMatch(byte address, byte readerNumber, byte type, byte format, byte qualityThreshold, byte[] templateData)
        {
            var biometricTemplate = new BiometricTemplateData(readerNumber, (BiometricType)type, (BiometricFormat)format,
                qualityThreshold, templateData);
            await ExecuteCommandWithTimeout("Biometric Match Command", address,
                () => _controlPanel.ScanAndMatchBiometricTemplate(_connectionId, address, biometricTemplate,
                    TimeSpan.FromSeconds(30), CancellationToken.None));
        }

        public async Task<byte[]> SendGetPIVData(byte address, byte[] objectId, byte elementId, byte dataOffset)
        {
            var getPIVData = new GetPIVData(objectId, elementId, dataOffset);
            var result = await ExecuteCommand("Get PIV Data Command", address,
                () => _controlPanel.GetPIVData(_connectionId, address, getPIVData,
                    TimeSpan.FromSeconds(30), CancellationToken.None));

            if (result.Length > 0)
            {
                await File.WriteAllBytesAsync("PivData.bin", result);
                AddLogMessage($"PIV data saved to PivData.bin ({result.Length} bytes)");
            }

            return result;
        }

        public async Task<FileTransferResult> SendFileTransfer(byte address, byte type, byte[] data, byte messageSize,
            Action<ControlPanel.FileTransferStatus> progressCallback, CancellationToken cancellationToken)
        {
            var fragmentCount = 0;

            // Wrap the progress callback to count fragments
            Action<ControlPanel.FileTransferStatus> wrappedCallback = status =>
            {
                if (status.CurrentOffset > 0)
                {
                    // Calculate fragment count based on message size
                    fragmentCount = (status.CurrentOffset + messageSize - 1) / messageSize;
                }
                progressCallback?.Invoke(status);
            };

            var result = await _controlPanel.FileTransfer(_connectionId, address, type, data, messageSize,
                wrappedCallback, cancellationToken);

            // Final fragment count calculation
            if (data.Length > 0)
            {
                fragmentCount = (data.Length + messageSize - 1) / messageSize;
            }

            return new FileTransferResult { FragmentCount = fragmentCount, Status = result };
        }

        public async Task SendCustomCommand(byte address, CommandData commandData)
        {
            await _controlPanel.SendCustomCommand(_connectionId, address, commandData);
        }

        // Configuration Methods
        public void UpdateConnectionSettings(int pollingInterval, bool isTracing)
        {
            _settings.PollingInterval = pollingInterval;
            _settings.IsTracing = isTracing;
            StatusChanged?.Invoke(this, "Connection settings updated");
        }

        public void SaveConfiguration()
        {
            SaveConfiguration(_currentConfigFilePath ?? _lastConfigFilePath);
        }

        public void SaveConfiguration(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("File path cannot be empty", nameof(filePath));
                }

                var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(filePath, json);
                _currentConfigFilePath = filePath;
                AddLogMessage($"Configuration saved successfully to {Path.GetFileName(filePath)}");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
            }
        }

        public void LoadConfiguration()
        {
            LoadConfiguration(_lastConfigFilePath);
        }

        public void LoadConfiguration(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("File path cannot be empty", nameof(filePath));
                }

                if (!File.Exists(filePath))
                {
                    throw new FileNotFoundException($"Configuration file not found: {filePath}");
                }

                string json = File.ReadAllText(filePath);
                _settings = JsonSerializer.Deserialize<Settings>(json) ?? GetDefaultSettings();
                _currentConfigFilePath = filePath;
                AddLogMessage($"Configuration loaded successfully from {Path.GetFileName(filePath)}");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
            }
        }

        public void ParseOSDPCaptureFile(string filePath, byte? filterAddress, bool ignorePollsAndAcks, byte[] key)
        {
            try
            {
                var json = File.ReadAllText(filePath);
                var messageSpy = new MessageSpy(key);
                var entries = messageSpy.ParseCaptureFile(json)
                    .Where(entry => FilterAddress(entry, filterAddress) && FilterPollsAndAcks(entry, ignorePollsAndAcks));
                
                var textBuilder = BuildTextFromEntries(entries);
                var outputPath = Path.ChangeExtension(filePath, ".txt");
                File.WriteAllText(outputPath, textBuilder.ToString());
                
                // Update the last used directory for next time
                _lastOsdpConfigFilePath = Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory;
                
                AddLogMessage($"OSDP Cap file parsed successfully. Output saved to: {outputPath}");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
            }
        }

        // Utility Methods
        public void ClearHistory()
        {
            lock (_messageLock)
            {
                _messageHistory.Clear();
            }
            StatusChanged?.Invoke(this, "Message history cleared");
        }

        public void AddLogMessage(string message)
        {
            lock (_messageLock)
            {
                var acuEvent = new ACUEvent
                {
                    Timestamp = DateTime.Now,
                    Title = "System",
                    Message = message,
                    Type = ACUEventType.Information
                };
                
                _messageHistory.Add(acuEvent);
                
                // Keep only the last 100 messages
                if (_messageHistory.Count > 100)
                {
                    _messageHistory.RemoveAt(0);
                }
                
                MessageReceived?.Invoke(this, acuEvent);
            }
        }

        public bool CanSendCommand()
        {
            return IsConnected && _settings.Devices.Count > 0;
        }

        public string[] GetDeviceList()
        {
            return _settings.Devices
                .OrderBy(device => device.Address)
                .Select(device => $"{device.Address} : {device.Name}")
                .ToArray();
        }

        public string GetLastOsdpConfigDirectory()
        {
            return _lastOsdpConfigFilePath;
        }

        // Private helper methods
        private async Task<T> ExecuteCommand<T>(string commandName, byte address, Func<Task<T>> commandFunction)
        {
            try
            {
                var result = await commandFunction();
                AddLogMessage($"{commandName} for address {address}\n{result}\n{new string('*', 30)}");
                return result;
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
                throw;
            }
        }

        private async Task<T> ExecuteCommandWithTimeout<T>(string commandName, byte address, Func<Task<T>> commandFunction)
        {
            try
            {
                var result = await commandFunction();
                AddLogMessage($"{commandName} for address {address}\n{result}\n{new string('*', 30)}");
                return result;
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
                throw;
            }
        }

        private void OnDiscoveryProgress(DiscoveryResult current)
        {
            string additionalInfo = current.Status switch
            {
                DiscoveryStatus.Started => string.Empty,
                DiscoveryStatus.LookingForDeviceOnConnection => $"\n    Connection baud rate {current.Connection.BaudRate}...",
                DiscoveryStatus.ConnectionWithDeviceFound => $"\n    Connection baud rate {current.Connection.BaudRate}",
                DiscoveryStatus.LookingForDeviceAtAddress => $"\n    Address {current.Address}...",
                _ => string.Empty
            };

            AddLogMessage($"Device Discovery Progress: {current.Status}{additionalInfo}");
        }

        private bool FilterAddress(OSDPCaptureEntry entry, byte? address)
        {
            return !address.HasValue || entry.Packet.Address == address.Value;
        }

        private bool FilterPollsAndAcks(OSDPCaptureEntry entry, bool ignorePollsAndAcks)
        {
            if (!ignorePollsAndAcks) return true;
            
            return (entry.Packet.CommandType != null && entry.Packet.CommandType != OSDP.Net.Messages.CommandType.Poll) ||
                   (entry.Packet.ReplyType != null && entry.Packet.ReplyType != OSDP.Net.Messages.ReplyType.Ack);
        }

        private StringBuilder BuildTextFromEntries(IEnumerable<OSDPCaptureEntry> entries)
        {
            var formatter = new OSDPPacketTextFormatter();
            var textBuilder = new StringBuilder();
            DateTime lastEntryTimeStamp = DateTime.MinValue;

            foreach (var entry in entries)
            {
                TimeSpan? delta = lastEntryTimeStamp > DateTime.MinValue
                    ? entry.TimeStamp - lastEntryTimeStamp
                    : null;
                lastEntryTimeStamp = entry.TimeStamp;

                textBuilder.Append(formatter.FormatPacket(entry.Packet, entry.TimeStamp, delta));
            }

            return textBuilder;
        }

        // Event handlers for ControlPanel events
        private void OnConnectionStatusChanged(object sender, ControlPanel.ConnectionStatusEventArgs args)
        {
            var deviceName = _settings.Devices.SingleOrDefault(device => device.Address == args.Address)?.Name ?? "[Unknown]";
            var eventArgs = new ConnectionStatusChangedEventArgs
            {
                Address = args.Address,
                IsConnected = args.IsConnected,
                IsSecureChannelEstablished = args.IsSecureChannelEstablished,
                DeviceName = deviceName
            };
            
            ConnectionStatusChanged?.Invoke(this, eventArgs);
            
            var statusMessage = $"Device '{deviceName}' at address {args.Address} is now " +
                               $"{(args.IsConnected ? (args.IsSecureChannelEstablished ? "connected with secure channel" : "connected with clear text") : "disconnected")}";
            
            AddLogMessage(statusMessage);
        }

        private void OnNakReplyReceived(object sender, ControlPanel.NakReplyEventArgs args)
        {
            _lastNak.TryRemove(args.Address, out var lastNak);
            _lastNak.TryAdd(args.Address, args);
            
            if (lastNak != null && lastNak.Address == args.Address &&
                lastNak.Nak.ErrorCode == args.Nak.ErrorCode)
            {
                return;
            }

            AddLogMessage($"!!! Received NAK reply for address {args.Address} !!!\n{args.Nak}");
        }

        private void OnLocalStatusReportReplyReceived(object sender, ControlPanel.LocalStatusReportReplyEventArgs args)
        {
            AddLogMessage($"Local status updated for address {args.Address}\n{args.LocalStatus}");
        }

        private void OnInputStatusReportReplyReceived(object sender, ControlPanel.InputStatusReportReplyEventArgs args)
        {
            AddLogMessage($"Input status updated for address {args.Address}\n{args.InputStatus}");
        }

        private void OnOutputStatusReportReplyReceived(object sender, ControlPanel.OutputStatusReportReplyEventArgs args)
        {
            AddLogMessage($"Output status updated for address {args.Address}\n{args.OutputStatus}");
        }

        private void OnReaderStatusReportReplyReceived(object sender, ControlPanel.ReaderStatusReportReplyEventArgs args)
        {
            AddLogMessage($"Reader tamper status updated for address {args.Address}\n{args.ReaderStatus}");
        }

        private void OnRawCardDataReplyReceived(object sender, ControlPanel.RawCardDataReplyEventArgs args)
        {
            AddLogMessage($"Received raw card data reply for address {args.Address}\n{args.RawCardData}");
        }

        private void OnKeypadReplyReceived(object sender, ControlPanel.KeypadReplyEventArgs args)
        {
            AddLogMessage($"Received keypad data reply for address {args.Address}\n{args.KeypadData}");
        }

        public void Dispose()
        {
            try
            {
                if (_controlPanel != null)
                {
                    var shutdownTask = _controlPanel.Shutdown();
                    shutdownTask.Wait();
                }
                _packetCaptureTracer?.Dispose();
                _loggerFactory?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error during disposal: {ex.Message}");
                // Don't re-throw to allow graceful shutdown
            }
        }
    }

    /// <summary>
    /// Result of a file transfer operation containing both fragment count and status
    /// </summary>
    public class FileTransferResult
    {
        /// <summary>
        /// Number of fragments sent during the file transfer
        /// </summary>
        public int FragmentCount { get; set; }

        /// <summary>
        /// Final status returned from the device
        /// </summary>
        public FileTransferStatus.StatusDetail Status { get; set; }
    }
}
