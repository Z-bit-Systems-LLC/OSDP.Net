using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ACUConsole.Configuration;
using ACUConsole.Model;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;

namespace ACUConsole
{
    /// <summary>
    /// Interface for ACU Console presenter to enable testing and separation of concerns
    /// </summary>
    public interface IACUConsolePresenter : IDisposable
    {
        // Events
        event EventHandler<ACUEvent> MessageReceived;
        event EventHandler<string> StatusChanged;
        event EventHandler<ConnectionStatusChangedEventArgs> ConnectionStatusChanged;
        event EventHandler<Exception> ErrorOccurred;

        // Properties
        bool IsConnected { get; }
        Guid ConnectionId { get; }
        IReadOnlyList<ACUEvent> MessageHistory { get; }
        Settings Settings { get; }
        string CurrentConfigFilePath { get; }

        // Connection Methods
        Task StartSerialConnection(string portName, int baudRate, int replyTimeout);
        Task StartTcpServerConnection(int portNumber, int baudRate, int replyTimeout);
        Task StartTcpClientConnection(string host, int portNumber, int baudRate, int replyTimeout);
        Task StopConnection();

        // Device Management Methods
        void AddDevice(string name, byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey,
            SecureChannelVersion secureChannelVersion);
        void UpdateDevice(byte originalAddress, string name, byte address, bool useCrc, bool useSecureChannel,
            byte[] secureChannelKey, SecureChannelVersion secureChannelVersion);
        void RemoveDevice(byte address);
        Task PairDevice(byte address, IProgress<OSDP.Net.Pairing.PairingProgress> progress = null);
        Task<string> DiscoverDevice(string portName, int pingTimeout, int reconnectDelay, CancellationToken cancellationToken = default);

        // Command Methods
        Task SendACUReceiveSize(byte address, byte maximumReceiveSize);
        Task<OSDP.Net.Model.ReplyData.DeviceCapabilities> SendDeviceCapabilities(byte address);
        Task SendIdReport(byte address);
        Task<ExtendedDeviceIdentification> SendExtendedIdReport(byte address);
        Task SendInputStatus(byte address);
        Task SendLocalStatus(byte address);
        Task SendOutputStatus(byte address);
        Task SendReaderStatus(byte address);
        Task SendCommunicationConfiguration(byte address, byte newAddress, int newBaudRate);
        Task SendOutputControl(byte address, byte outputNumber, bool activate);
        Task SendReaderLedControl(Model.DialogInputs.ReaderLedControlInput input);
        Task SendReaderBuzzerControl(Model.DialogInputs.ReaderBuzzerControlInput input);
        Task SendReaderTextOutput(Model.DialogInputs.ReaderTextOutputInput input);
        Task SendManufacturerSpecific(byte address, byte[] vendorCode, byte[] data);
        Task SendEncryptionKeySet(byte address, byte[] key);
        Task SendBiometricRead(byte address, byte readerNumber, byte type, byte format, byte quality);
        Task SendBiometricMatch(byte address, byte readerNumber, byte type, byte format, byte qualityThreshold, byte[] templateData);
        Task<FileTransferResult> SendFileTransfer(byte address, byte type, byte[] data, byte messageSize,
            Action<OSDP.Net.ControlPanel.FileTransferStatus> progressCallback, CancellationToken cancellationToken);
        Task<byte[]> SendGetPIVData(byte address, byte[] objectId, byte elementId, byte dataOffset);

        // Custom Commands
        Task SendCustomCommand(byte address, CommandData commandData);

        // Configuration Methods
        void UpdateConnectionSettings(int pollingInterval, bool isTracing);
        void SaveConfiguration();
        void SaveConfiguration(string filePath);
        void LoadConfiguration();
        void LoadConfiguration(string filePath);
        void ParseOSDPCaptureFile(string filePath, byte? filterAddress, bool ignorePollsAndAcks, byte[] key);

        // Utility Methods
        void ClearHistory();
        void AddLogMessage(string message);
        bool CanSendCommand();
        string[] GetDeviceList();
        string GetLastOsdpConfigDirectory();
    }

    public class ConnectionStatusChangedEventArgs : EventArgs
    {
        public byte Address { get; init; }
        public bool IsConnected { get; init; }
        public bool IsSecureChannelEstablished { get; init; }
        public string DeviceName { get; init; }
    }
}