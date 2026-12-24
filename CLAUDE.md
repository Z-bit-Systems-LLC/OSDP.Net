# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Memory Storage

The `/memory` directory contains local session memory for Claude Code:
- **Purpose**: Store recommendations, notes, and context between Claude Code sessions
- **Not committed**: This directory is git-ignored and exists only on your local machine
- **Update as needed**: Remove completed items, add new discoveries, track ongoing improvements
- **Files**: Markdown documents with implementation notes, future improvements, architectural decisions, etc.

## PowerShell
- **Always use PowerShell Core (`pwsh`)** instead of Windows PowerShell (`powershell`)
- Scripts in this repository use modern PowerShell features (e.g., multi-argument `Join-Path`) that require PowerShell Core
- Run scripts with: `pwsh -File script.ps1`

## Build Commands
- Build project: `dotnet build`
- Build with specific configuration: `dotnet build --configuration Release`

## Test Commands
- Run all tests: `dotnet test`
- Run a specific test: `dotnet test --filter "FullyQualifiedName=OSDP.Net.Tests.{TestClass}.{TestMethod}"`
- Run tests with specific configuration: `dotnet test --configuration Release`

## Code Inspection
- **IMPORTANT**: Azure pipeline runs ReSharper code inspection and will fail the build if there are any warnings or errors
- Always run ReSharper code inspection before committing changes
- Run inspection: `jb inspectcode OSDP.Net.sln --output=inspectcode-results.xml`
- The command will create a SARIF JSON report with inspection results
- Check counts (run with `pwsh`):
  - Errors: `(Select-String -Path inspectcode-results.xml -Pattern '"level": "error",' -SimpleMatch).Count` (must be 0)
  - Warnings: `(Select-String -Path inspectcode-results.xml -Pattern '"level": "warning",' -SimpleMatch).Count` (must be 0)
- View details of errors and warnings (run with `pwsh`):
```pwsh
$json = Get-Content inspectcode-results.xml -Raw | ConvertFrom-Json
$issues = $json.runs[0].results | Where-Object { $_.level -eq 'error' -or $_.level -eq 'warning' }
foreach ($issue in $issues) {
    Write-Host "$($issue.level.ToUpper()): $($issue.ruleId)" -ForegroundColor $(if($issue.level -eq 'error'){'Red'}else{'Yellow'})
    Write-Host "  Message: $($issue.message.text)"
    Write-Host "  File: $($issue.locations[0].physicalLocation.artifactLocation.uri)"
    Write-Host "  Line: $($issue.locations[0].physicalLocation.region.startLine)"
    Write-Host ""
}
```
- "note" level issues are style suggestions and don't block builds
- If JetBrains.ReSharper.GlobalTools is not installed, run: `dotnet tool install -g JetBrains.ReSharper.GlobalTools`
- Fix all warnings and errors before creating commits

## Code Style Guidelines
- Follow default ReSharper C# coding style conventions
- Maintain abbreviations in uppercase (ACU, LED, OSDP, PIN, PIV, UID, SCBK)
- Follow async/await patterns for asynchronous operations
- Use dependency injection for testability
- Follow Arrange-Act-Assert pattern in tests
- Implement proper exception handling with descriptive messages
- Avoid blocking event threads
- Use interfaces for abstraction (e.g., IOsdpConnection)
- New commands should follow the existing command/reply model pattern
- Place commands in appropriate namespaces (Model/CommandData or Model/ReplyData)

## Project Structure
- Core library in `/src/OSDP.Net`
- Tests in `/test/OSDP.Net.Tests`
- Console applications in `/src/ACUConsole` and `/src/PDConsole`
- Sample applications in `/src/samples`

## Documentation
- **API Usage Guide**: See `/docs/api-usage-guide.md` for examples of ACU and PD usage
- **Tracing Guide**: See `/docs/tracing-guide.md` for packet capture and debugging
- **Supported Commands**: See `/docs/supported_commands.md` for OSDP v2.2 implementation status
- **Line Quality Protocol**: See `/docs/line-quality-protocol.md` for how the RS-485 line quality test works, for anyone building a compatible controller or responder
- **Line Quality CLI**: See `/src/OSDP.Net.LineQuality.Cli/README.md` for the `osdp-linequality` tool
- **API Reference**: Built by the `docs` CI job (`ci/docs.yml`) on each `v*` tag and published to https://z-bitco.com/osdp-net/api/. `scripts/Test-DocLinks.ps1` checks the links from the Markdown docs into it, and `pwsh -File scripts/Publish-Documentation.ps1` runs it after a local build

## OSDP Specification Reference
- **IMPORTANT**: The full SIA OSDP v2.2.2 standard is available locally at `/docs/spec/SIA-OSDP-2.2-2.txt`
- **Always consult it** when implementing or reviewing commands, replies, secure channel behavior, framing, or timing — cite section numbers rather than relying on recall
- It is a large plain-text file; use Grep to locate sections (e.g. `Grep pattern:"osdp_MFG" path:"docs/spec"`) instead of reading it end to end
- The file is git-ignored via `/docs/spec/.gitignore` (copyrighted SIA material) — **never commit it, quote it at length in commits, or copy it into public documentation**. Reference it by section number instead.

## Terminal GUI Development
- **Style Guide**: See `/docs/terminal-gui-style-guide.md` for comprehensive guidelines on creating dialogs and UI components
- **Console Applications**: PDConsole and ACUConsole use **Terminal.Gui v2** for interactive terminal interfaces. v2 uses split namespaces (`Terminal.Gui.App`, `Terminal.Gui.ViewBase`, `Terminal.Gui.Views`, `Terminal.Gui.Drawing`), an instance-based `IApplication` (the static `Application` API is obsolete), and object-initializer widget construction.
- **Dialog Standards**: All dialogs must follow the established patterns for layout, spacing, validation, and user experience
- **Dialog Sizing**: Dialogs MUST use `Height = Dim.Auto()` (not a fixed height) so the v2 button-bar/padding row cannot clip content
- **Drop-Down Requirements**: Use `DropDownList` (v2 replacement for the removed `ComboBox`); it MUST use the `.ConfigureForOptimalUX()` extension and a minimum width of 30 characters. Single-choice lists use `OptionSelector` (v2 replacement for `RadioGroup`/`ScrollView`).
- **Dialog Organization**: Place dialogs in `{Console}/Dialogs/` and input models in `{Console}/Model/DialogInputs/`

## OSDP Implementation
- **Command Implementation Status**: See `/docs/supported_commands.md` for current implementation status of OSDP v2.2 commands and replies
- **Device (PD) Implementation**: The `Device` class in `/src/OSDP.Net/Device.cs` provides the base implementation for OSDP Peripheral Devices
- **Command Handlers**: All command handlers are virtual methods in the Device class that can be overridden by specific device implementations
- **Connection Architecture**:
  - Use `TcpClientOsdpConnection` for ACUs connecting to remote PDs
  - Use `TcpConnectionListener` + `TcpOsdpConnection` for PDs accepting ACU connections
  - Use `TcpServerOsdpConnection` for ACUs accepting device connections
  - Use `SerialPortConnectionListener` for serial-based PD implementations
  - Wrap a listener in `SharedConnectionListener` to run several PDs on one connection; each `Device` listens with its own `CreateDeviceListener()`

## API Notes
- Use `ILoggerFactory` for logging (the `ILogger<ControlPanel>` constructor is deprecated)
- `Device.StartListening()` is async - always use `await`
- For device discovery, use `DiscoverDevice(IEnumerable<IOsdpConnection>, DiscoveryOptions)`
- Subscribe to specific reply events (e.g., `RawCardDataReplyReceived`, `KeypadReplyReceived`) rather than a generic reply handler

## Tracing and Debugging
- Use `OSDP.Net.Tracing` namespace for packet capture
- `TraceEntry` provides raw packet data with direction and address
- Support for `.osdpcap` file format for Wireshark-compatible captures
- Enable tracing via `StartConnection(connection, pollInterval, isTracing: true)`

## Domain-Specific Terms
- Maintain consistent terminology for domain-specific terms like APDU, INCITS, OSDP, osdpcap, rmac, Wiegand

## Prompt Aliases
When the user says these phrases, interpret them as the corresponding command:
- **"release the code"** / **"release the library"** → Perform a full library release in three steps: (1) regenerate the Doxygen documentation locally and check the links into it by running `pwsh -File scripts/Publish-Documentation.ps1` (CI publishes the API reference from the tag); (2) run `pwsh -File ci/release.ps1 -AutoConfirm` to bump the version, tag, and push; (3) create a corresponding GitHub release at https://github.com/Z-bit-Systems-LLC/OSDP.Net/releases using `gh release create v<new-version> --repo Z-bit-Systems-LLC/OSDP.Net --title "v<new-version>" --notes "<changelog>"`, where the changelog is built from the commits since the previous tag
- **"inspect the code"** → Run ReSharper code inspection and analyze results using the commands in the "Code Inspection" section above: run `jb inspectcode OSDP.Net.sln --output=inspectcode-results.xml`, then use the PowerShell commands to check for errors/warnings and display details