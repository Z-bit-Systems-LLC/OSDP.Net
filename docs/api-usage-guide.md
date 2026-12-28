# OSDP.Net API Usage Guide

This guide provides examples and best practices for using the OSDP.Net library to build Access Control Units (ACU) and Peripheral Devices (PD).

## Table of Contents

1. [Getting Started](#getting-started)
2. [Building an Access Control Unit (ACU)](#building-an-access-control-unit-acu)
3. [Building a Peripheral Device (PD)](#building-a-peripheral-device-pd)
4. [Connection Types](#connection-types)
5. [Security Configuration](#security-configuration)
6. [Command and Reply Handling](#command-and-reply-handling)
7. [Error Handling](#error-handling)
8. [Logging and Tracing](#logging-and-tracing)

## Getting Started

Install the NuGet package:

```bash
dotnet add package OSDP.Net
```

Basic using statements:

```csharp
using OSDP.Net;
using OSDP.Net.Connections;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tracing;
using OSDP.Net.PanelCommands.DeviceDiscover;
using Microsoft.Extensions.Logging;
```

## Building an Access Control Unit (ACU)

An ACU manages and communicates with multiple peripheral devices.

### Basic ACU Setup

```csharp
// Create a control panel (ACU)
var controlPanel = new ControlPanel();

// Set up serial connection to a device
var connection = new SerialPortOsdpConnection("COM1", 9600);
var connectionId = controlPanel.StartConnection(connection);

// Add a device to the connection
controlPanel.AddDevice(connectionId, 0, true, true); // address=0, useSecureChannel=true, useCrc=true
```

### Sending Commands

```csharp
// Send an LED control command
var ledCommand = new ReaderLedControls
{
    LedControls = new[]
    {
        new ReaderLedControl
        {
            LedNumber = 0,
            TemporaryReaderControlCode = TemporaryReaderControlCode.SetTemporaryState,
            TemporaryOnTime = 5,
            TemporaryOffTime = 5,
            PermanentReaderControlCode = PermanentReaderControlCode.SetPermanentState,
            PermanentOnTime = 0,
            PermanentOffTime = 0,
            LedColor = LedColor.Red
        }
    }
};

await controlPanel.ReaderLedControl(connectionId, 0, ledCommand);

// Send a buzzer control command
var buzzerCommand = new ReaderBuzzerControl
{
    ToneCode = ToneCode.Default,
    OnTime = 3,
    OffTime = 1,
    RepeatCount = 2
};

await controlPanel.ReaderBuzzerControl(connectionId, 0, buzzerCommand);
```

### Reading Device Information

```csharp
// Get device identification
var deviceId = await controlPanel.IdReport(connectionId, 0);
Console.WriteLine($"Device: {deviceId.VendorCode}, Model: {deviceId.ModelNumber}");

// Get device capabilities  
var capabilities = await controlPanel.DeviceCapabilities(connectionId, 0);
foreach (var capability in capabilities.Capabilities)
{
    Console.WriteLine($"Function: {capability.Function}, Compliance: {capability.Compliance}");
}

// Check device status
var isOnline = controlPanel.IsOnline(connectionId, 0);
Console.WriteLine($"Device online: {isOnline}");
```

## Building a Peripheral Device (PD)

A PD responds to commands from an ACU and can report events.

### Basic PD Setup

```csharp
public class MyDevice : Device
{
    // DeviceConfiguration requires ClientIdentification with vendor code and serial number
    // These values should match what HandleIdReport() returns
    public MyDevice() : base(new DeviceConfiguration(
        new ClientIdentification([0x12, 0x34, 0x56], 12345))
    {
        Address = 0,
        RequireSecurity = true,
        SecurityKey = SecurityContext.DefaultKey
    })
    {
    }

    // Override command handlers as needed
    protected override PayloadData HandleIdReport()
    {
        return new DeviceIdentification(
            vendorCode: [0x12, 0x34, 0x56],
            modelNumber: 1,
            version: 1,
            serialNumber: 12345,
            firmwareMajor: 1,
            firmwareMinor: 0,
            firmwareBuild: 1
        );
    }

    protected override PayloadData HandleDeviceCapabilities()
    {
        return new DeviceCapabilities([
            new DeviceCapability(CapabilityFunction.ContactStatusMonitoring, 1, 4)
        ]);
    }
}

// Start the device
var device = new MyDevice();
var listener = new SerialPortConnectionListener("COM1", 9600);
await device.StartListening(listener);
```

### Handling Commands

```csharp
public class MyDevice : Device
{
    protected override PayloadData HandleOutputControl(OutputControls commandPayload)
    {
        foreach (var control in commandPayload.Controls)
        {
            Console.WriteLine($"Setting output {control.OutputNumber} to {control.ControlCode}");
            // Implement your output control logic here
        }
        return new Ack();
    }

    protected override PayloadData HandleReaderLEDControl(ReaderLedControls commandPayload)
    {
        foreach (var led in commandPayload.LedControls)
        {
            Console.WriteLine($"Setting LED {led.LedNumber} to {led.LedColor}");
            // Implement your LED control logic here
        }
        return new Ack();
    }
}
```

### Receiving a File Transfer

A PD accepts `osdp_FILETRANSFER` by overriding `HandleFileTransfer`. The base implementation NAKs,
declaring that the device accepts no file transfers. `FileTransferReceiver` does the reassembly and
produces the `osdp_FTSTAT` reply each fragment requires, so the override is usually just a handoff.

```csharp
public class MyDevice : Device
{
    private readonly FileTransferReceiver _fileTransfer = new();

    protected override PayloadData HandleFileTransfer(FileTransferFragment commandPayload)
    {
        var status = _fileTransfer.AcceptFragment(commandPayload);

        if (_fileTransfer.IsComplete)
        {
            File.WriteAllBytes($"received-{_fileTransfer.FileType:X2}.bin", _fileTransfer.GetFile());
            _fileTransfer.Reset();
        }

        return status;
    }
}
```

The receiver reports `OkToProceed` until the final byte arrives and `FileContentsProcessed` when the
file is complete. It rejects malformed fragments with a negative status, which aborts the transfer at
the ACU. Retransmitted or overlapping fragments are absorbed; a fragment that would leave a gap is
rejected, because the spec requires monotonically increasing offsets and the PD cannot request a
resend. Use `TotalSize` and `ReceivedSize` to report progress, and `Reset()` to discard a partial
transfer (for example on `osdp_ABORT`).

Constructor and property options:

- `new FileTransferReceiver(maximumFileSize)` caps the size accepted, rejecting an oversized header
  before allocating. Defaults to `FileTransferReceiver.DefaultMaximumFileSize` (16 MB).
- `RequestedDelay` asks the ACU to wait before sending the next fragment.
- `UpdateMessageMaximum` asks the ACU to change its fragment size.
- `Action` sets the control flags, such as leaving the secure channel for the transfer.

The ACU must know how large a message the PD can receive, so advertise
`CapabilityFunction.ReceiveBufferSize` in the PD's capabilities. Its compliance and "number of" bytes
are the LSB and MSB of the byte count (OSDP v2.2.2 Annex B.11), so 1024 bytes is `(0x00, 0x04)`.

### Several PDs on One Connection

PDs on an RS-485 bus share one line. To run several `Device` instances on one serial port or TCP
listener, wrap its listener in a `SharedConnectionListener` and give each device its own listener
from `CreateDeviceListener()`:

```csharp
// MyReader derives from Device and passes its configuration to the base constructor
DeviceConfiguration ReaderConfiguration(byte address) =>
    new(new ClientIdentification([0x12, 0x34, 0x56], address)) { Address = address };

using var line = new SharedConnectionListener(new SerialPortConnectionListener("COM3", 9600));

var readerOne = new MyReader(ReaderConfiguration(1));
var readerTwo = new MyReader(ReaderConfiguration(2));

await readerOne.StartListening(line.CreateDeviceListener());
await readerTwo.StartListening(line.CreateDeviceListener());
```

Each device reads its own copy of every byte on the line and ignores frames sent to other addresses,
as a PD on a real bus does. Each keeps its own secure channel, so each device can have its own key.

- Give every device its own address.
- The serial port opens when the first device starts listening and closes after the last one
  stops. One device can stop and start again without disturbing the others.
- A device whose read loop ends on an error, such as a frame that stops partway, rejoins the line a
  second later, as a serial listener reopens its port.
- `SharedConnectionListener` owns the listener passed to it and disposes it.
- While more than one device shares the line, none of them answers the broadcast address 0x7F,
  which assumes a single PD (OSDP v2.2.2 subclause 5.4). `ControlPanel.DiscoverDevice` finds a
  connection through that address, so it can't discover a line with several PDs. Add each device to
  the ACU by its address instead.
- The line runs at one baud rate. If a device accepts `osdp_COMSET`, its `HandleCommunicationSet`
  override should reply with the baud rate the line already runs at. It should also keep the device's
  current address when another device already has the requested one. A PD that can't comply replies
  with the values it will use (OSDP v2.2.2 subclause 6.13).

## Connection Types

### Serial Connections

```csharp
// Serial connection (ACU connecting to PD)
var serialConnection = new SerialPortOsdpConnection("COM1", 9600);

// Serial listener (PD accepting connections from ACU)
var serialListener = new SerialPortConnectionListener("COM1", 9600);

// Shared listener (several PDs on one serial port, see "Several PDs on One Connection")
var sharedListener = new SharedConnectionListener(new SerialPortConnectionListener("COM1", 9600));
await myDevice.StartListening(sharedListener.CreateDeviceListener());
```

### TCP Connections

```csharp
// TCP Client (ACU connecting to PD)
var tcpClient = new TcpClientOsdpConnection(IPAddress.Parse("192.168.1.100"), 3001);

// TCP Server (ACU accepting connections from PDs)
var tcpServer = new TcpServerOsdpConnection(IPAddress.Any, 3001);

// TCP Listener (PD accepting connections from ACU)
var tcpListener = new TcpConnectionListener(IPAddress.Any, 3001);
```

### Browser (Blazor WebAssembly)

`ControlPanel` runs in a Blazor WebAssembly app, including secure channel. The browser has no serial port or socket API that .NET can use, so the built-in connection classes don't work there. Derive your own connection from `OsdpConnection` and pass the bytes through JS interop, for example to the Web Serial API in Chrome and Edge:

```csharp
public sealed class WebSerialOsdpConnection(IJSObjectReference serial, int baudRate) : OsdpConnection(baudRate)
{
    public override async Task Open()
    {
        await serial.InvokeVoidAsync("open", BaudRate, DotNetObjectReference.Create(this));
        IsOpen = true;
    }

    public override async Task Close()
    {
        IsOpen = false;
        await serial.InvokeVoidAsync("close");
    }

    public override Task WriteAsync(byte[] buffer) => serial.InvokeVoidAsync("write", buffer).AsTask();

    // Queue the bytes that JavaScript passes to a [JSInvokable] method, and return them here.
    // Return 0 when the token is canceled, rather than throwing.
    public override Task<int> ReadAsync(byte[] buffer, CancellationToken token) => ...
}
```

Things to know:

- The browser only shows its serial port picker in response to a click, so choose the port before calling `StartConnection`.
- Browsers have no native AES, so secure channel uses a BouncyCastle implementation there. This is automatic, unless OSDP.Net was built with another crypto library (see [Choosing the Crypto Library](#choosing-the-crypto-library)).
- `BouncyCastle.Cryptography` is not marked as trimmable, so the whole assembly ships unless the app sets `<TrimMode>full</TrimMode>`. With it, the part secure channel uses is about 18 KB.

## Security Configuration

### Setting Up Secure Communication

```csharp
// Device configuration with security
// ClientIdentification uses vendor code (3 bytes) + serial number for the secure channel cUID
var deviceConfig = new DeviceConfiguration(new ClientIdentification([0x12, 0x34, 0x56], 12345))
{
    Address = 0,
    RequireSecurity = true,
    SecurityKey = new byte[] { 0x4A, 0x7D, 0x2F, 0x91, 0xC3, 0x5E, 0x88, 0x12,
                              0xB6, 0x3C, 0xF4, 0x69, 0xA8, 0x1D, 0xE7, 0x52 },
    AllowUnsecured = [CommandType.Poll, CommandType.IdReport]
};
```

### Updating Security Keys

```csharp
// ACU can update device security key
var newKey = RandomNumberGenerator.GetBytes(16);
var keyConfig = new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKey, newKey);

await controlPanel.EncryptionKeySet(connectionId, deviceAddress, keyConfig);
```

`EncryptionKeySet` throws an `ArgumentException` for anything other than a 16-byte key of type
`SecureChannelBaseKey`. Once the PD accepts the key, the control panel ends the secure channel session and
starts a new one with the new key. The PD uses its old key until then. Store the new key, so that the device
is added with it the next time the ACU starts.

### Choosing the Crypto Library

OSDP.Net uses BouncyCastle by default, and the published NuGet package is always built that way. To use
something else, build the library from source and set the `CryptoLibrary` build property:

| `CryptoLibrary` | AES | Random numbers | Dependency |
|---|---|---|---|
| `BouncyCastle` (default) | .NET, or BouncyCastle where the platform has no AES | BouncyCastle | `BouncyCastle.Cryptography` |
| `Platform` | .NET | .NET | None |

```shell
dotnet pack src/OSDP.Net/OSDP.Net.csproj --configuration Release -p:CryptoLibrary=Platform
```

This creates a package named `OSDP.Net.PlatformCrypto`, so it can't be confused with the published
`OSDP.Net` package of the same version. The assembly name, namespaces and API are the same. Reference one
package or the other, not both.

- .NET uses the operating system's crypto: OpenSSL on Linux and CNG on Windows.
- A `Platform` build has no AES fallback, so secure channel doesn't work in the browser.

To add another crypto library:

1. Add `CryptoProvider.<name>.cs` to `src/OSDP.Net/Messages/SecureChannel`, with the same members as
   `CryptoProvider.Platform.cs`.
2. Add its package reference to `OSDP.Net.csproj`, with the condition `'$(CryptoLibrary)' == '<name>'`.
3. Run the tests with `dotnet test test/OSDP.Net.Tests -p:CryptoLibrary=<name>`.

## Command and Reply Handling

### Sending Multiple Commands

```csharp
// Send multiple commands in sequence
var tasks = new List<Task>
{
    controlPanel.ReaderBuzzerControl(connectionId, 0, buzzerCommand),
    controlPanel.ReaderLedControl(connectionId, 0, ledCommand),
    controlPanel.OutputControl(connectionId, 0, outputCommand)
};

await Task.WhenAll(tasks);
```

### Handling Events

```csharp
// Subscribe to connection status changes
controlPanel.ConnectionStatusChanged += (sender, args) =>
{
    Console.WriteLine($"Connection {args.ConnectionId} address {args.Address}: Connected={args.IsConnected}, Secure={args.IsSecureChannelEstablished}");
};

// Subscribe to specific reply types
controlPanel.RawCardDataReplyReceived += (sender, args) =>
{
    Console.WriteLine($"Card read from device {args.Address}: {BitConverter.ToString(args.RawCardData.Data)}");
};

controlPanel.KeypadReplyReceived += (sender, args) =>
{
    Console.WriteLine($"Keypad data from device {args.Address}: {args.KeypadData}");
};

controlPanel.NakReplyReceived += (sender, args) =>
{
    Console.WriteLine($"NAK from device {args.Address}: {args.Nak.ErrorCode}");
};
```

## Error Handling

### Exception Handling

```csharp
try
{
    var result = await controlPanel.IdReport(connectionId, 0);
}
catch (NackReplyException ex)
{
    Console.WriteLine($"Device returned NACK: {ex.ErrorCode}");
}
catch (TimeoutException)
{
    Console.WriteLine("Command timed out");
}
catch (InvalidPayloadException ex)
{
    Console.WriteLine($"Invalid payload: {ex.Message}");
}
```

### Checking Connection Status

```csharp
if (!controlPanel.IsOnline(connectionId, deviceAddress))
{
    Console.WriteLine("Device is not responding");
    // Handle offline device
}
```

A PD is offline once it has gone 8 seconds without a valid reply (OSDP v2.2.2 subclause 5.7), and
`ConnectionStatusChanged` is raised then. While polling, the ACU sends fewer commands to a PD that
stops answering, so that a missing PD takes less of the bus:

1. A command that gets no reply is tried 3 times at the poll rate: the first send and two resends.
2. After that, the PD is sent one command a second until it goes offline.
3. Once it is offline, it is sent one command every 5 seconds.

Any reply from the PD ends the slowdown. A command that you send to a PD that is not answering waits
for the PD's next turn, which can be up to 5 seconds away.

## Logging and Tracing

### Setting Up Logging

```csharp
using Microsoft.Extensions.Logging;

// Use ILoggerFactory for logging (recommended)
var loggerFactory = LoggerFactory.Create(builder =>
    builder.AddConsole().SetMinimumLevel(LogLevel.Debug));

var controlPanel = new ControlPanel(loggerFactory);

// For Device (PD) implementations
var device = new MyDevice(deviceConfig, loggerFactory);
```

> **Note:** The `ControlPanel(ILogger<ControlPanel>)` constructor is deprecated. Always use `ILoggerFactory` instead.

### Enabling Packet Tracing

```csharp
// Enable tracing to .osdpcap file
var connectionId = controlPanel.StartConnection(connection, TimeSpan.FromSeconds(5), isTracing: true);

// Custom tracing with TraceEntry callback
controlPanel.StartConnection(connection, TimeSpan.FromSeconds(5),
    traceEntry => Console.WriteLine($"[{traceEntry.Direction}] Address: {traceEntry.Address} Data: {BitConverter.ToString(traceEntry.Data)}"));
```

For more details on tracing capabilities, see the [Tracing Guide](tracing-guide.md).

## Best Practices

1. **Always use secure channels in production** - Set `RequireSecurity = true`
2. **Handle timeouts gracefully** - Network issues are common in access control systems
3. **Implement proper logging** - Essential for debugging and monitoring
4. **Use appropriate polling intervals** - OSDP requires regular polling to supervise PDs
5. **Validate device responses** - Check for NACK replies and handle appropriately
6. **Test with real hardware** - Simulators may not catch all edge cases

This guide covers the most common scenarios. For complete API documentation, refer to the XML documentation comments in the source code.