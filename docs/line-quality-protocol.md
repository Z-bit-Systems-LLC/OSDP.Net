# Line Quality Test Protocol

The line quality test shows whether an RS-485 line can carry OSDP, and at which baud rates. One end, the **controller**, sends known bit patterns to a **responder** at the other end, which sends them back. The controller counts what is lost or damaged, then moves both ends to the next baud rate and repeats.

This document is for developers who want to build a controller or responder, in any device or language, that works with OSDP.Net and with other compatible testers. It covers the messages, the timing, the order of a run and how results are judged.

It follows the [OSDP Line Quality Test Procedure v1.2](https://gist.github.com/bytedreamer/94d039c3eb033ec62b4806161f690125), which also covers wiring, test fixtures and the report template. Where OSDP.Net makes its own choice, this document says so. OSDP section numbers refer to OSDP v2.2.2.

- [How a run works](#how-a-run-works)
- [Framing](#framing)
- [Messages](#messages)
- [Test patterns](#test-patterns)
- [Building a responder](#building-a-responder)
- [Building a controller](#building-a-controller)
- [Judging the results](#judging-the-results)
- [Example frames](#example-frames)
- [Checking your implementation](#checking-your-implementation)

## How a run works

1. Both ends start at 9600 baud.
2. The controller sends an empty echo request to check that a responder is there.
3. The controller sends every pattern at every length, many times, and counts the outcome of each one.
4. The controller asks the responder to change to the next baud rate. Both ends switch, and the controller checks that the responder is there.
5. Steps 3 and 4 repeat for each baud rate, from lowest to highest.
6. The controller returns the responder to 9600 baud.

Only two commands are needed: **echo** and **baud rate change**. Both travel in the manufacturer specific command and reply, osdp_MFG (0x80) and osdp_MFGREP (0x90).

A responder doesn't need osdp_POLL, osdp_ID, osdp_CAP, osdp_COMSET or secure channel, so it can be a small dedicated device.

## Framing

Every message is a normal OSDP frame with these settings:

| Item | Value |
|---|---|
| Characters | 8 data bits, no parity, 1 stop bit |
| Address | 125 (0x7D) in commands, 0xFD in replies |
| Check characters | CRC-16. Don't use the checksum. |
| Secure channel | Never. There is no security control block. |
| Command / reply code | 0x80 / 0x90 |
| Vendor code | `02 00 0A`, the first 3 bytes of the data |
| Longest frame | 128 bytes, the receive buffer that OSDP section 5.6 guarantees |

- **Why no secure channel:** encryption turns every pattern into random-looking data, so the patterns would no longer test anything.
- **CRC-16:** polynomial 0x1021, initial value 0x1D0F, no bit reflection and no final XOR. It covers every byte from the start of message (0x53) to the last data byte, and is sent low byte first (OSDP Annex C).
- **Leading 0xFF:** a sender must hold the line in the marking state for one character time before each frame (OSDP section 5.7). OSDP.Net does this by sending one 0xFF. It is not part of the frame, its length or its CRC. A receiver must skip everything before 0x53.

There are two separate sequence numbers:

| | Where | Values | Use |
|---|---|---|---|
| Control sequence | Low 2 bits of the control byte | 1, 2, 3, 1, ... | Normal OSDP sequence (section 5.9). 0 is not used, because it means that communication was reset. |
| Test sequence | Byte 4 of the data | 0x00 to 0xFF, then 0x00 | Matches a reply to its command. |

The responder copies both into its reply.

## Messages

Offsets count from the first data byte, after the command or reply code. All fields are one byte unless noted.

### Echo request (command)

| Offset | Field | Value |
|---:|---|---|
| 0 | Vendor code (3 bytes) | `02 00 0A` |
| 3 | Command ID | `01` |
| 4 | Test sequence | 0x00 to 0xFF |
| 5 | Pattern ID | See [Test patterns](#test-patterns) |
| 6 | Length | Number of test data bytes, 0 to 113 |
| 7 | Test data | *Length* bytes of the pattern |

### Echo response (reply)

| Offset | Field | Value |
|---:|---|---|
| 0 | Vendor code (3 bytes) | `02 00 0A` |
| 3 | Reply ID | `01` |
| 4 | Test sequence | Copied from the request |
| 5 | Status | See below |
| 6 | Length | Number of test data bytes, 0 if the status is not `00` |
| 7 | Test data | The bytes that were received |

| Status | Meaning |
|---|---|
| `00` | Success |
| `01` | Unknown pattern ID |
| `02` | The length is more than the responder can take |
| `03` | Busy. OSDP.Net's responder never sends it. |

### Baud rate change (command)

| Offset | Field | Value |
|---:|---|---|
| 0 | Vendor code (3 bytes) | `02 00 0A` |
| 3 | Command ID | `02` |
| 4 | Test sequence | 0x00 to 0xFF |
| 5 | Baud rate ID | See below |

| ID | Baud rate | ID | Baud rate |
|---|---:|---|---:|
| `00` | 9600 | `04` | 115200 |
| `01` | 19200 | `05` | 230400 |
| `02` | 38400 | `06` | 460800 |
| `03` | 57600 | | |

460800 is not an OSDP baud rate (section 5.2). OSDP.Net only tests it when asked to. IDs from `07` up are reserved.

### Baud rate change acknowledgement (reply)

| Offset | Field | Value |
|---:|---|---|
| 0 | Vendor code (3 bytes) | `02 00 0A` |
| 3 | Reply ID | `02` |
| 4 | Test sequence | Copied from the command |
| 5 | Status | See below |

| Status | Meaning | How OSDP.Net's controller records the rate |
|---|---|---|
| `00` | The responder switches after this reply | Tested |
| `01` | The responder doesn't support this rate | Untested |
| `02` | The responder supports the rate but can't switch to it | Failed |

The responder stays at the current rate after `01` or `02`.

Use `01` for a rate the device can never run at. The procedure records a rate as untested after either status, but OSDP.Net counts `02` as a failure of the rate.

## Test patterns

| ID | Name | Byte *i* of the test data | First 8 bytes |
|---|---|---|---|
| `00` | All zeros | 0x00 | `00 00 00 00 00 00 00 00` |
| `01` | All ones | 0xFF | `FF FF FF FF FF FF FF FF` |
| `02` | Alternating A | 0xAA | `AA AA AA AA AA AA AA AA` |
| `03` | Alternating 5 | 0x55 | `55 55 55 55 55 55 55 55` |
| `04` | Sequential | *i* AND 0xFF | `00 01 02 03 04 05 06 07` |
| `05` | Walking one | 1 shifted left by (*i* MOD 8) | `01 02 04 08 10 20 40 80` |

## Building a responder

### Which reply to send

Check a received frame in this order and use the first row that matches:

| Received | Reply |
|---|---|
| Wrong CRC, or a frame that can't be read | None |
| Any address byte other than 0x7D. That includes the broadcast address 0x7F, and 0xFD, which marks a reply: a responder that hears its own replies must not answer them. | None |
| Any command other than osdp_MFG | osdp_NAK, error code 0x03 |
| osdp_MFG with another vendor code, an unknown command ID, or data too short for its fields | osdp_NAK, error code 0x03 |
| Echo request with an unknown pattern ID | Echo response, status `01`, length 0 |
| Echo request with a length over 113. A device with a larger buffer may accept more. | Echo response, status `02`, length 0 |
| Echo request with less test data than its length says | osdp_NAK, error code 0x02 |
| Any other echo request | Echo response, status `00`, with the first *Length* bytes of the received data |
| Baud rate change to an unknown or unsupported rate | Acknowledgement, status `01`. Stay at the current rate. |
| Any other baud rate change | Acknowledgement, status `00`, then switch |

- **Send back the bytes you received.** Never rebuild them from the pattern ID. That would repair damaged data and hide the errors the test is looking for.
- **Stay silent on a wrong CRC.** Any byte of a damaged frame can be wrong, including the address. The controller counts the missing reply.
- **Accept every length from 0 to 113**, not only the ones OSDP.Net sends.
- **Answer every command as a new one.** Don't resend a stored reply when a control sequence number repeats.

### Timing

- Wait at least two character times after the command before replying, and start the reply within 200 ms (OSDP section 5.7).
- Don't clear the receive buffer when sending a reply. The next command may already be arriving.
- If a command stops partway, drop it and look for the next 0x53. OSDP section 5.8 gives 20 ms as the nominal pause to allow between characters. Allow more if a USB adapter delivers bytes in bursts, but stay under 150 ms. The controller sends its next command about 200 ms after the damaged one, and a responder that is still waiting takes it for the rest of that one and loses both. OSDP.Net's responder waits 150 ms.

### Changing the baud rate

```mermaid
sequenceDiagram
    participant C as Controller
    participant R as Responder
    C->>R: Baud rate change (current rate)
    R->>C: Acknowledgement, status 00 (current rate)
    Note over C,R: Both wait 100 ms after the acknowledgement has left the line, then switch
    C->>R: Echo request, length 0 (new rate)
    R->>C: Echo response (new rate)
```

1. Send the acknowledgement at the **current** rate.
2. Wait until its last bit has left the line. A write call often returns while bytes are still in a buffer. If the hardware can't tell you when it has finished, wait for the time the frame takes: *bytes* × 10 ÷ *baud rate* seconds, or 15 ms for this reply at 9600 baud.
3. Wait another 100 ms, switch, and be ready to receive at once.

### Getting back to 9600 baud

- **Start at 9600 baud** after power-up.
- **Return to 9600 baud after 30 seconds without a valid command** for address 125. When a line can't carry the new rate, the controller has no way to call the responder back. This saves a trip to power cycle it.

### Also recommended

- **Show activity**, such as a counter or an LED that blinks for each command. The controller can't tell a missing responder from one whose replies get lost on the way back. A responder that shows activity settles it.
- **Show the current baud rate.**
- **Reset the receiver after repeated read errors.** Noise can leave a UART in an error state. Don't mistake that for an idle line. OSDP.Net reopens the port after 3 errors in a row.

## Building a controller

### Finding the responder

At 9600 baud, send an echo request with pattern `02` and length 0, up to 3 times. A valid reply to any of them is enough. The first exchange is often the slowest, so one try isn't reliable.

If nothing answers, [search the other rates](#searching-for-a-lost-responder). If that finds nothing either, stop and report that there is no responder.

### Sending the patterns

At each baud rate, send these 16 combinations:

| Pattern | Lengths |
|---|---|
| `00`, `01`, `02`, `03` | 0, 48, 113 |
| `04`, `05` | 48, 113 |

With 113 bytes of test data, both the command and the reply are exactly 128 bytes.

The profile sets how often each combination is sent:

| Profile | Times each | Commands per rate | Smallest loss it can detect | Time at 9600 baud |
|---|---:|---:|---:|---:|
| Screening | 10 | 160 | about 1.9% | about 30 seconds |
| Qualification | 60 | 960 | about 0.31% | about 3 minutes |
| Extended | 200 | 3200 | about 0.094% | about 10 minutes |

For each command:

1. Send it and wait up to 200 ms for the reply to start. Count from the **end** of the command, not from the write call.
2. Record the response time: from the end of the command to the first byte that arrives.
3. Read the rest of the frame and [count the outcome](#counting-the-outcome).
4. Advance both sequence numbers, **also after a timeout**. A general OSDP device answers a repeated control sequence number with its previous reply, which would hide the loss.
5. Wait at least two character times before the next command.

**Never send a pattern again after a failure.** A second try that works would hide the loss that the test is there to measure. Only the check for a responder and the baud rate changes may be repeated.

### Counting the outcome

Count each command once, in the first row that matches:

| Outcome | When | Usual cause |
|---|---|---|
| Timeout | No start of message (0x53) within 200 ms | Open line, no power, wrong address, or a command that arrived damaged |
| Integrity error | A reply started, but it is incomplete or its CRC is wrong | Weak signal, interference, reflections |
| NAK | The reply is osdp_NAK | The responder refused the command |
| Pattern mismatch | The CRC is right, but the address (0xFD), reply type, test sequence, status, length or data is not | A fault in the responder, or damage that the CRC missed |
| Received | Everything matches | |

Report these counts separately, because each one points to a different fault.

OSDP.Net's controller doesn't check the control sequence number of the reply. Other controllers may, so a responder must still copy it.

### Changing the baud rate

1. Send the baud rate change at the current rate. The reply must be an acknowledgement with the same test sequence number. OSDP.Net sends the command once.
2. If the status is `00`, wait 100 ms after the end of the acknowledgement and switch.
3. Send the same empty echo request as in [Finding the responder](#finding-the-responder), up to 3 times.
4. If it is answered, start sending the patterns.

| What happened | Record the rate as |
|---|---|
| Status `01` | **Untested.** This is a limit of the device, not of the line. |
| No valid acknowledgement, or status `02` | **Failed** |
| Acknowledged, but no answer at the new rate | **Failed** |

### Searching for a lost responder

Search when a baud rate change isn't acknowledged, or when there is no answer at the new rate. The responder may have switched even though its acknowledgement was lost.

1. Try 9600 baud, then the other rates from lowest to highest. Send up to 2 empty echo requests at each. OSDP.Net only tries the rates selected for the run.
2. If the responder answers, continue the run from that rate. The rate that caused the search stays failed.
3. If nothing answers, go back to 9600 baud before trying the next rate. Staying at the highest rate would make every later rate fail as well.

After a failed rate, the responder can stay out of reach until it returns to 9600 baud by itself, up to 30 seconds later. OSDP.Net doesn't wait for that, so rates tested right after a failure may fail for this reason alone.

### Finishing

Send a baud rate change to 9600 and check the acknowledgement. OSDP.Net tries up to 3 times. If none is acknowledged, tell the user which rate the responder may still be at.

The procedure then asks for an echo request at 9600 baud to confirm that the responder is there. OSDP.Net skips that check.

## Judging the results

Judge each baud rate by the first row that matches:

| Result | When |
|---|---|
| **UNTESTED** | The responder doesn't support the rate |
| **FAIL** | The rate change failed, fewer than 99.0% of the commands were answered correctly, or a response took more than 200 ms |
| **MARGINAL** | There was at least one failure of any kind, or a response took more than 150 ms |
| **PASS** | Everything else |

In the Screening profile, one failure in 160 is MARGINAL and two are a FAIL.

- **Recommended baud rate:** the highest rate with a PASS.
- **Overall result:** the best result at any rate. A run can pass overall while some rates failed, so always show the result for each rate.

**A PASS doesn't prove that nothing is ever lost.** With *N* commands and no failures, the loss rate is below about 3 ÷ *N*, with 95% confidence. Show the profile and this limit next to every result. Only the Extended profile can support a claim of 99.9% success.

**Response times from a PC say little about the line.** USB serial adapters often hold received bytes for up to 16 ms, at both ends. Use the times only to check the 200 ms limit, unless the controller has a UART of its own.

## Example frames

Use these to test your framing and CRC. The leading 0xFF is not shown.

**Echo request and response.** Pattern `02`, length 0, control sequence 1, test sequence 0:

```
Command  53 7D 0F 00 05 80 02 00 0A 01 00 02 00 5E 6B
Reply    53 FD 0F 00 05 90 02 00 0A 01 00 00 00 29 9A
```

| Bytes of the command | Meaning |
|---|---|
| `53` | Start of message |
| `7D` | Address 125 |
| `0F 00` | Frame length, 15 bytes, low byte first |
| `05` | Control byte: sequence 1, plus 0x04 for CRC |
| `80` | osdp_MFG |
| `02 00 0A` | Vendor code |
| `01` | Command ID, echo request |
| `00` | Test sequence |
| `02` | Pattern ID, alternating A |
| `00` | Length |
| `5E 6B` | CRC 0x6B5E, low byte first |

**Echo with data.** Pattern `04`, length 16, control sequence 2, test sequence 7:

```
Command  53 7D 1F 00 06 80 02 00 0A 01 07 04 10 00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 03 5B
Reply    53 FD 1F 00 06 90 02 00 0A 01 07 00 10 00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 84 93
```

**Baud rate change to 115200.** Control sequence 3, test sequence 8:

```
Command  53 7D 0E 00 07 80 02 00 0A 02 08 04 44 C7
Reply    53 FD 0E 00 07 90 02 00 0A 02 08 00 11 39
```

**Unknown pattern ID** `06`, answered with status `01`:

```
Command  53 7D 0F 00 05 80 02 00 0A 01 09 06 00 0B 39
Reply    53 FD 0F 00 05 90 02 00 0A 01 09 01 00 89 37
```

**Unsupported baud rate ID** `07`, answered with status `01`:

```
Command  53 7D 0E 00 05 80 02 00 0A 02 09 07 B0 4B
Reply    53 FD 0E 00 05 90 02 00 0A 02 09 01 A7 95
```

**Length 5 with only 3 bytes of data**, answered with osdp_NAK, error code 0x02:

```
Command  53 7D 12 00 05 80 02 00 0A 01 09 02 05 AA AA AA 9D 85
Reply    53 FD 09 00 05 41 02 AB A8
```

**Any other command**, here osdp_POLL, answered with osdp_NAK, error code 0x03:

```
Command  53 7D 08 00 05 60 26 A5
Reply    53 FD 09 00 05 41 03 8A B8
```

## Checking your implementation

Test against the [`osdp-linequality`](../src/OSDP.Net.LineQuality.Cli/README.md) command-line tool, which can take either role:

```
# Your responder on the line, OSDP.Net as the controller
osdp-linequality run --port COM3 --rates 9600 --osdpcap capture.osdpcap

# Your controller on the line, OSDP.Net as the responder
osdp-linequality respond --port COM7
```

Start at 9600 baud on a short cable that is known to be good, and expect no failures. Then run every rate, so that each baud rate change is tested. The `--osdpcap` option saves all the traffic for Wireshark.

| Problem | Likely cause |
|---|---|
| No responder found, but the responder shows activity | The replies don't get back. Check the driver enable timing of the responder. |
| No responder found, and the controller hears its own commands | The transceiver echoes what it sends. Turn off the receiver while sending. |
| Only length 113 fails | The receive or send buffer is smaller than 128 bytes |
| Pattern mismatches with a correct CRC | A fault in the responder, not in the line |
| 9600 baud works, but every rate change fails | The responder switches before its acknowledgement has left the line, or isn't ready 100 ms after it |

**On an installed bus, stop the access control unit first.** Readers ignore address 125, but two devices sending commands on one line collide, and the test would count those collisions as line faults.

The OSDP.Net source is in [`src/OSDP.Net/LineQuality`](../src/OSDP.Net/LineQuality): `LineQualityResponder` is the responder, `LineQualityTest` is the controller, and `LineQualityProtocol` has the constants and patterns.
