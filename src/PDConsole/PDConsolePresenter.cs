using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using log4net.Config;
using Microsoft.Extensions.Logging;
using OSDP.Net;
using OSDP.Net.Connections;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using PDConsole.Configuration;
using PDConsole.FileTransfer;
using PDConsole.Model.DialogInputs;
using PDConsole.Tracing;

namespace PDConsole
{
    /// <summary>
    /// Presenter class that manages the PDConsole business logic and device interactions
    /// </summary>
    public class PDConsolePresenter(Settings settings) : IPDConsolePresenter
    {
        private const string SingleFileRepositoryName = "PDConsole";

        private Settings _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        private readonly List<CommandEvent> _commandHistory = new();

        private PDDevice _device;
        private IOsdpConnectionListener _connectionListener;
        private CancellationTokenSource _cancellationTokenSource;
        private string _currentSettingsFilePath;
        private ILoggerFactory _loggerFactory;
        private PDPacketCaptureTracer _packetCaptureTracer;

        // Most recent file transfer state, shown in the device status line. Progress arrives once per
        // fragment, so redraws are rate limited to keep a large transfer from saturating the UI thread.
        private FileTransferEvent _fileTransferState;
        private DateTime _lastFileTransferReport = DateTime.MinValue;
        private static readonly TimeSpan FileTransferReportInterval = TimeSpan.FromMilliseconds(250);

        // Events
        public event EventHandler<CommandEvent> CommandReceived;
        public event EventHandler<string> StatusChanged;
        public event EventHandler<string> ConnectionStatusChanged;
        public event EventHandler<Exception> ErrorOccurred;
        public event EventHandler<FileTransferEvent> FileTransferChanged;

        // Properties
        public bool IsDeviceRunning => _device != null && _connectionListener != null;
        public IReadOnlyList<CommandEvent> CommandHistory => _commandHistory.AsReadOnly();
        public Settings Settings => _settings;
        public string CurrentSettingsFilePath => _currentSettingsFilePath;

        // Device Control Methods
        public async Task StartDevice()
        {
            if (IsDeviceRunning)
            {
                throw new InvalidOperationException("Device is already running");
            }

            try
            {
                _cancellationTokenSource = new CancellationTokenSource();

                // Create device configuration
                var vendorCode = ConvertHexStringToBytes(_settings.Device.VendorCode, 3);
                var serialNumber = ParseSerialNumber(_settings.Device.SerialNumber);
                var (requireSecurity, securityKey) = ResolveSecurity(_settings.Security);
                var pairingMode = _settings.Security.SecureChannelMode == SecureChannelMode.Pairing;
                var deviceConfig = new DeviceConfiguration(new ClientIdentification(vendorCode, serialNumber))
                {
                    Address = _settings.Device.Address,
                    RequireSecurity = requireSecurity,
                    SecurityKey = securityKey,
                    // Pairing derives a 32-byte SCBK, so it always targets OSDP 3.
                    SecureChannelVersion = pairingMode
                        ? SecureChannelVersion.OSDP3
                        : _settings.Security.SecureChannelVersion
                };

                if (pairingMode)
                {
                    deviceConfig.Pairing = BuildPairingConfiguration();
                }

                // Wire up logging if enabled
                ILoggerFactory loggerFactory = null;
                if (_settings.EnableLogging)
                {
                    EnsureLoggerFactory();
                    loggerFactory = _loggerFactory;
                }

                // Create the device
                _device = new PDDevice(deviceConfig, _settings.Device, loggerFactory);
                _device.CommandReceived += OnDeviceCommandReceived;
                _device.EncryptionKeyChanged += OnEncryptionKeyChanged;
                _device.FileTransferProgress += OnFileTransferProgress;
                _device.FileTransferCompleted += OnFileTransferCompleted;

                // Create a connection listener based on type, optionally wrapped with packet capture
                var listener = CreateConnectionListener();
                if (_settings.EnableTracing)
                {
                    _packetCaptureTracer = new PDPacketCaptureTracer();
                    listener = new TracingConnectionListener(listener, _packetCaptureTracer);
                }
                _connectionListener = listener;

                // Start listening
                await _device.StartListening(_connectionListener);

                var connectionString = GetConnectionString();
                ConnectionStatusChanged?.Invoke(this, $"Listening on {connectionString}");
                StatusChanged?.Invoke(this, "Device started successfully");
            }
            catch (Exception ex)
            {
                await StopDevice();
                ErrorOccurred?.Invoke(this, ex);
                throw;
            }
        }

        public async Task StopDevice()
        {
            try
            {
                _cancellationTokenSource?.Cancel();
                _connectionListener?.Dispose();

                if (_device != null)
                {
                    _device.CommandReceived -= OnDeviceCommandReceived;
                    _device.EncryptionKeyChanged -= OnEncryptionKeyChanged;
                    _device.FileTransferProgress -= OnFileTransferProgress;
                    _device.FileTransferCompleted -= OnFileTransferCompleted;
                    await _device.StopListening();
                }

                ConnectionStatusChanged?.Invoke(this, "Not Started");
                StatusChanged?.Invoke(this, "Device stopped");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
            }
            finally
            {
                _packetCaptureTracer?.Dispose();
                _packetCaptureTracer = null;
                _device = null;
                _connectionListener = null;
                _cancellationTokenSource = null;
            }
        }

        public void SendSimulatedCardRead(string cardData)
        {
            if (!IsDeviceRunning)
            {
                throw new InvalidOperationException("Device is not running");
            }

            if (string.IsNullOrEmpty(cardData))
            {
                throw new ArgumentException("Card data cannot be empty", nameof(cardData));
            }

            _device.SendSimulatedCardRead(cardData);
        }

        public void SimulateKeypadEntry(string keys)
        {
            if (!IsDeviceRunning)
            {
                throw new InvalidOperationException("Device is not running");
            }

            if (string.IsNullOrEmpty(keys))
            {
                throw new ArgumentException("Keypad data cannot be empty", nameof(keys));
            }

            _device.SimulateKeypadEntry(keys);
        }

        public void ClearHistory()
        {
            _commandHistory.Clear();
            StatusChanged?.Invoke(this, "Command history cleared");
        }

        public string GetDeviceStatusText()
        {
            var status = $"Address: {_settings.Device.Address} | Security: {_settings.Security.SecureChannelMode}";

            // Only shown once the ACU has reported its receive buffer size via osdp_ACURXSIZE.
            var acuMaxReceiveSize = _device?.AcuMaxReceiveSize;
            if (acuMaxReceiveSize != null)
            {
                status += $" | ACU RX Size: {acuMaxReceiveSize} bytes";
            }

            if (_fileTransferState != null)
            {
                status += $" | File: {_fileTransferState}";
            }

            return status;
        }

        // Settings Management Methods
        public void LoadSettings(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("File path cannot be empty", nameof(filePath));
                }

                if (!File.Exists(filePath))
                {
                    throw new FileNotFoundException($"Settings file not found: {filePath}");
                }

                if (IsDeviceRunning)
                {
                    throw new InvalidOperationException("Cannot load settings while device is running. Stop the device first.");
                }

                var json = File.ReadAllText(filePath);
                _settings = JsonSerializer.Deserialize<Settings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    Converters = { new JsonStringEnumConverter() }
                }) ?? new Settings();

                _currentSettingsFilePath = filePath;
                StatusChanged?.Invoke(this, $"Settings loaded from {Path.GetFileName(filePath)}");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
                throw;
            }
        }

        public void SaveSettings(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("File path cannot be empty", nameof(filePath));
                }

                var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Converters = { new JsonStringEnumConverter() }
                });

                File.WriteAllText(filePath, json);
                _currentSettingsFilePath = filePath;
                StatusChanged?.Invoke(this, $"Settings saved to {Path.GetFileName(filePath)}");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
                throw;
            }
        }

        public void SetCurrentSettingsFilePath(string filePath)
        {
            _currentSettingsFilePath = filePath;
        }

        public void UpdateSerialConnection(string portName, int baudRate)
        {
            if (IsDeviceRunning)
            {
                throw new InvalidOperationException("Cannot update connection settings while device is running. Stop the device first.");
            }

            _settings.Connection.SerialPortName = portName;
            _settings.Connection.SerialBaudRate = baudRate;
            StatusChanged?.Invoke(this, "Serial connection settings updated");
        }

        public void ApplyActivationSettings(ActivateDeviceInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));

            if (IsDeviceRunning)
            {
                throw new InvalidOperationException("Cannot change settings while device is running. Stop the device first.");
            }

            _settings.Connection.Type = ConnectionType.Serial;
            _settings.Connection.SerialPortName = input.PortName;
            _settings.Connection.SerialBaudRate = input.BaudRate;

            _settings.Security.SecureChannelMode = input.SecureChannelMode;
            _settings.Security.SecureChannelVersion = input.SecureChannelVersion;
            if (input.SecureChannelMode == SecureChannelMode.Secure)
            {
                _settings.Security.SecureChannelKey = input.SecureChannelKey;
            }
            _settings.Security.Pairing.UseDemoCa = input.UseDemoCa;
            _settings.Security.Pairing.DeviceSeedHex = input.DeviceSeedHex;

            StatusChanged?.Invoke(this, $"Activation settings updated ({input.SecureChannelMode})");
        }

        public void UpdateSimulationSettings(string cardNumber, string pinNumber)
        {
            _settings.Simulation.CardNumber = cardNumber ?? _settings.Simulation.CardNumber;
            _settings.Simulation.PinNumber = pinNumber ?? _settings.Simulation.PinNumber;
        }

        // Private Methods
        private IOsdpConnectionListener CreateConnectionListener()
        {
            switch (_settings.Connection.Type)
            {
                case ConnectionType.Serial:
                    return new SerialPortConnectionListener(
                        _settings.Connection.SerialPortName,
                        _settings.Connection.SerialBaudRate);

                case ConnectionType.TcpServer:
                    return new TcpConnectionListener(
                        _settings.Connection.TcpServerPort,
                        9600);

                default:
                    throw new NotSupportedException($"Connection type {_settings.Connection.Type} not supported");
            }
        }

        private string GetConnectionString()
        {
            return _settings.Connection.Type switch
            {
                ConnectionType.Serial => $"{_settings.Connection.SerialPortName} @ {_settings.Connection.SerialBaudRate}",
                ConnectionType.TcpServer => $"{_settings.Connection.TcpServerAddress}:{_settings.Connection.TcpServerPort}",
                _ => "Unknown"
            };
        }

        private void OnDeviceCommandReceived(object sender, CommandEvent e)
        {
            _commandHistory.Add(e);

            // Keep only the last 100 commands
            if (_commandHistory.Count > 100)
            {
                _commandHistory.RemoveAt(0);
            }

            CommandReceived?.Invoke(this, e);
        }

        /// <summary>
        /// Persists a new secure channel key set by the ACU via osdp_KEYSET and switches the
        /// stored mode to Secure so subsequent runs use the new key.
        /// </summary>
        private void OnEncryptionKeyChanged(object sender, byte[] newKey)
        {
            // A KEYSET only completes over an established secure channel (install or secure mode).
            if (_settings.Security.SecureChannelMode == SecureChannelMode.ClearText)
            {
                return;
            }

            _settings.Security.SecureChannelKey = Convert.ToHexString(newKey);
            _settings.Security.SecureChannelMode = SecureChannelMode.Secure;

            StatusChanged?.Invoke(this, "Secure channel key updated by ACU");

            try
            {
                if (!string.IsNullOrWhiteSpace(_currentSettingsFilePath))
                {
                    SaveSettings(_currentSettingsFilePath);
                }
            }
            catch
            {
                // SaveSettings already surfaced the failure via ErrorOccurred; swallow here so the
                // KEYSET reply is still sent to the ACU.
            }
        }

        private void OnFileTransferProgress(object sender, FileTransferEvent e)
        {
            _fileTransferState = e;

            // Raised once per fragment on the connection loop. Reporting every one would queue a UI
            // redraw per fragment and stall the replies the ACU is waiting on.
            var now = DateTime.UtcNow;
            if (now - _lastFileTransferReport < FileTransferReportInterval)
            {
                return;
            }

            _lastFileTransferReport = now;
            FileTransferChanged?.Invoke(this, e);
        }

        private void OnFileTransferCompleted(object sender, FileTransferEvent e)
        {
            _fileTransferState = e;
            _lastFileTransferReport = DateTime.UtcNow;

            StatusChanged?.Invoke(this, e.Error != null
                ? $"File transfer failed: {e.Error}"
                : $"File transfer complete: {e.SavedFilePath}");

            FileTransferChanged?.Invoke(this, e);
        }

        /// <summary>
        /// Builds the asymmetric pairing configuration for the PD from the current settings and
        /// device identity, wiring the persistence callback that commits a derived SCBK.
        /// </summary>
        private OSDP.Net.Pairing.PairingConfiguration BuildPairingConfiguration()
        {
            var identity = new OSDP.Net.Pairing.DeviceIdentity(
                string.IsNullOrWhiteSpace(_settings.Device.ExtendedId.Manufacturer)
                    ? _settings.Device.VendorCode
                    : _settings.Device.ExtendedId.Manufacturer,
                _settings.Device.Model,
                _settings.Device.SerialNumber);

            var ca = OSDP.Net.Pairing.CertificateAuthority.Demo();
            byte[] seed = null;
            if (!string.IsNullOrWhiteSpace(_settings.Security.Pairing.DeviceSeedHex))
            {
                seed = Convert.FromHexString(_settings.Security.Pairing.DeviceSeedHex.Replace(" ", "").Replace("-", ""));
            }

            var credentials = OSDP.Net.Pairing.PairingCredentials.Generate(identity, ca, seed);
            var trustAnchor = OSDP.Net.Pairing.PairingTrustAnchor.FromCa(ca);

            return new OSDP.Net.Pairing.PairingConfiguration(credentials, trustAnchor)
            {
                OnScbkEstablished = OnPairingScbkEstablished
            };
        }

        /// <summary>
        /// Persists a pairing-derived SCBK, switches the PD to Secure/OSDP 3 mode, and reports the paired
        /// ACU identity. Returns true once the key is stored so the PD confirms success to the ACU.
        /// </summary>
        private Task<bool> OnPairingScbkEstablished(OSDP.Net.Pairing.PairingResult result,
            CancellationToken token)
        {
            try
            {
                _settings.Security.SecureChannelKey = Convert.ToHexString(result.Scbk);
                _settings.Security.SecureChannelMode = SecureChannelMode.Secure;
                _settings.Security.SecureChannelVersion = SecureChannelVersion.OSDP3;

                if (!string.IsNullOrWhiteSpace(_currentSettingsFilePath))
                {
                    SaveSettings(_currentSettingsFilePath);
                }

                var identity = result.PeerIdentity;
                var thumbprint = Convert.ToHexString(result.PeerCertificate.Thumbprint);
                AddPairingHistoryEntry("Asymmetric Pairing",
                    $"Paired with {identity.Manufacturer} {identity.Model} (S/N {identity.SerialNumber}).\n" +
                    $"Certificate thumbprint: {thumbprint}\n" +
                    "OSDP 3 key established; secure channel activating in place.");

                // Refresh the status line (Security -> Secure) via StatusChanged.
                StatusChanged?.Invoke(this, $"Paired with {identity.Manufacturer} {identity.Model}; OSDP 3 active.");

                // No restart required: the running OSDP 3 channel activates the derived key in place
                // (deterministically, right after the pairing Result reply is sent), so the ACU's
                // subsequent OSDP 3 handshake uses the paired key. Persisting the settings above simply
                // ensures a future cold start comes up in Secure mode with the same key.
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex);
                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// Adds a synthetic entry to the command history so pairing lifecycle events are visible in the
        /// PD console alongside received commands.
        /// </summary>
        private void AddPairingHistoryEntry(string description, string details)
        {
            var entry = new CommandEvent
            {
                Timestamp = DateTime.Now,
                Description = description,
                Details = details
            };

            _commandHistory.Add(entry);
            if (_commandHistory.Count > 100)
            {
                _commandHistory.RemoveAt(0);
            }

            CommandReceived?.Invoke(this, entry);
        }

        /// <summary>
        /// Maps the configured <see cref="SecureChannelMode"/> to the library's
        /// RequireSecurity/SecurityKey pair. Install mode keys with the well-known default key,
        /// Secure mode uses the configured key, and ClearText disables the secure channel.
        /// </summary>
        private static (bool RequireSecurity, byte[] SecurityKey) ResolveSecurity(SecuritySettings security)
        {
            bool isOSDP3 = security.SecureChannelVersion == SecureChannelVersion.OSDP3;
            byte[] defaultKey = isOSDP3 ? SecuritySettings.DefaultOSDP3Key : SecuritySettings.DefaultKey;

            switch (security.SecureChannelMode)
            {
                case SecureChannelMode.Install:
                    return (true, defaultKey);

                case SecureChannelMode.Secure:
                    return (true, ParseSecureChannelKey(security.SecureChannelKey, isOSDP3));

                case SecureChannelMode.Pairing:
                    // Pairing runs in cleartext; the placeholder key is unused until the exchange
                    // derives the real 32-byte SCBK and the mode switches to Secure.
                    return (false, SecuritySettings.DefaultOSDP3Key);

                case SecureChannelMode.ClearText:
                default:
                    return (false, defaultKey);
            }
        }

        private static byte[] ParseSecureChannelKey(string hexKey, bool isOSDP3)
        {
            var cleaned = (hexKey ?? string.Empty).Replace(" ", "").Replace("-", "");

            byte[] key;
            try
            {
                key = Convert.FromHexString(cleaned);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("Secure channel key must be a valid hex string.");
            }

            int expectedLength = isOSDP3 ? 32 : 16;
            if (key.Length != expectedLength)
            {
                throw new InvalidOperationException(
                    $"Secure channel key must be {expectedLength} bytes ({expectedLength * 2} hex characters), but was {key.Length} bytes.");
            }

            return key;
        }

        private static byte[] ConvertHexStringToBytes(string hex, int expectedLength)
        {
            hex = hex.Replace(" ", "").Replace("-", "");
            var bytes = new byte[expectedLength];

            for (int i = 0; i < Math.Min(hex.Length / 2, expectedLength); i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }

            return bytes;
        }

        private static uint ParseSerialNumber(string serialNumber)
        {
            if (string.IsNullOrEmpty(serialNumber))
            {
                return 0;
            }

            // Try to parse as a number first
            if (uint.TryParse(serialNumber, out var result))
            {
                return result;
            }

            // If not a number, hash the string to get a consistent serial number
            uint hash = 0;
            foreach (char c in serialNumber)
            {
                hash = (hash * 31) + c;
            }
            return hash;
        }

        public void Dispose()
        {
            _ = StopDevice();
            _cancellationTokenSource?.Dispose();
            _loggerFactory?.Dispose();
        }

        /// <summary>
        /// Lazily creates the log4net-backed logger factory used by the device, configuring
        /// log4net from log4net.config the first time it is needed.
        /// </summary>
        private void EnsureLoggerFactory()
        {
            if (_loggerFactory != null) return;

            // Detect single-file deployment: Assembly.Location is empty in a single-file bundle.
            var entryAssembly = Assembly.GetEntryAssembly();
#pragma warning disable IL3000 // Deliberately checking Location to detect single-file deployment
            var isSingleFile = string.IsNullOrEmpty(entryAssembly?.Location);
#pragma warning restore IL3000

            if (isSingleFile)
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
            else
            {
                ConfigureLog4Net();
                _loggerFactory = new LoggerFactory();
                _loggerFactory.AddLog4Net();
            }
        }

        private static void ConfigureLog4Net()
        {
            var repository = LogManager.GetRepository(
                Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly());

            var configFile = new FileInfo("log4net.config");
            if (configFile.Exists)
            {
                try
                {
                    XmlConfigurator.Configure(repository, configFile);
                }
                catch
                {
                    // Fall back to programmatic configuration if file loading fails.
                    ConfigureLog4NetProgrammatically(repository);
                }
            }
            else
            {
                ConfigureLog4NetProgrammatically(repository);
            }
        }

        private static log4net.Repository.ILoggerRepository ConfigureLog4NetForSingleFile()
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

        private static void ConfigureLog4NetProgrammatically(log4net.Repository.ILoggerRepository repository)
        {
            // Programmatic equivalent of log4net.config's RollingFileAppender writing to pdconsole.log.
            var layout = new log4net.Layout.PatternLayout(
                "%date [%thread] %-5level %logger - %message%newline");
            layout.ActivateOptions();

            var appender = new log4net.Appender.RollingFileAppender
            {
                File = Path.Combine(AppContext.BaseDirectory, "pdconsole.log"),
                AppendToFile = true,
                RollingStyle = log4net.Appender.RollingFileAppender.RollingMode.Size,
                MaxSizeRollBackups = 5,
                MaximumFileSize = "10MB",
                StaticLogFileName = true,
                Layout = layout
            };
            appender.ActivateOptions();

            var hierarchy = (log4net.Repository.Hierarchy.Hierarchy)repository;
            hierarchy.Root.Level = log4net.Core.Level.Info;
            hierarchy.Root.AddAppender(appender);

            // Match the OSDP.Net DEBUG override from log4net.config.
            if (hierarchy.GetLogger("OSDP.Net") is log4net.Repository.Hierarchy.Logger osdpLogger)
            {
                osdpLogger.Level = log4net.Core.Level.Debug;
            }

            hierarchy.Configured = true;
        }
    }
}