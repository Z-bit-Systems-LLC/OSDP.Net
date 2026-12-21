# OSDP 3 Asymmetric Device Pairing Implementation Guide

A language-agnostic reference for the OSDP.Net **asymmetric device pairing** profile: an
EDHOC-style, post-quantum key agreement that establishes the 32-byte OSDP 3 Secure Channel Base Key
(SCBK) out-of-band, replacing the Installation Mode / SCBK-D initialization routine.

> **Status: experimental.** This profile implements the direction proposed to the OSDP Technical
> Subcommittee (SC2 Pairing Discussion, June 2026). The command/reply codes and wire formats here
> are **not** SIA-assigned. It is intended for proof-of-concept and interoperability experiments.

## Table of Contents

1. [Introduction](#1-introduction)
2. [Relationship to OSDP 3](#2-relationship-to-osdp-3)
3. [Cryptographic Primitives](#3-cryptographic-primitives)
4. [X.509 Certificate Profile](#4-x509-certificate-profile)
5. [Handshake Protocol](#5-handshake-protocol)
6. [Transcript and Key Schedule](#6-transcript-and-key-schedule)
7. [Transport and Framing](#7-transport-and-framing)
8. [Failure Handling](#8-failure-handling)
9. [Test Vectors](#9-test-vectors)
10. [API Usage](#10-api-usage)
11. [Console Demonstration](#11-console-demonstration)
12. [Implementation Checklist](#12-implementation-checklist)

---

## 1. Introduction

Symmetric OSDP 3 (see [osdp3-overview.md](osdp3-overview.md)) proves that both the ACU and PD hold the
same secret (the SCBK) but provides no cryptographic device identity: a reader can be swapped for
another without detection, and the PD cannot verify it is talking to an acceptable ACU. Asymmetric
pairing addresses this by giving each device a certified key pair and running a mutually
authenticated key exchange whose only output is the SCBK. After pairing, the standard symmetric OSDP 3
handshake runs unchanged with the derived key.

Design goals:

- **Cryptographic device identity** via per-device certificates (802.1AR IDevID subject).
- **Mutual authentication**: each side verifies the other's certificate and a signature over the
  session transcript.
- **Post-quantum from day one**: ML-KEM-768 (FIPS 203) for key agreement, ML-DSA-44 (FIPS 204) for
  signatures. No classical primitives.
- **No Installation Mode**: the SCBK is established out-of-band; there is no SCBK-D for OSDP 3.

## 2. Relationship to OSDP 3

Pairing is a **separate, cleartext exchange** that precedes any secure channel. It does not modify
the OSDP 3 record layer or handshake. The complete flow is:

```
1. ACU adds the device unsecured and polls it in cleartext.
2. ACU runs the pairing exchange (osdp_PAIR / osdp_PAIRR) -> both sides derive a 32-byte SCBK.
3. ACU re-adds the device with SecureChannelVersion.OSDP3 and the derived SCBK.
4. The standard OSDP 3 handshake (CHLNG / CCRYPT / SCRYPT / RMAC_I) runs with the paired SCBK.
5. All subsequent traffic uses AES-256-GCM as described in osdp3-overview.md.
```

Pairing is strictly opt-in. A PD with no pairing configuration behaves exactly as a symmetric-only
device and NAKs the pairing command; pure pre-shared-key OSDP 3 (and OSDP 2) deployments are unaffected.

### Deterministic cleartext-to-OSDP-3 handoff (single connection)

Steps 2-4 above happen over the **same** connection, and the transition is deterministic. There is no
timing delays and no reconnect on the PD:

- When the PD processes message 3 it derives the SCBK, sends the single-fragment **Result reply in
  the clear**, and only then activates the derived key on its **running** OSDP 3 channel in place
  (switching that channel to full security). Because the activation happens strictly after the
  Result is sent, the PD is guaranteed to be ready before the ACU issues its first `CHLNG`.
- The ACU receives the Result, completes pairing, and immediately re-adds the device under OSDP 3. The
  protocol round-trip (PD activates -> Result -> ACU receives -> ACU challenges) enforces the
  ordering, so the OSDP 3 handshake establishes without any sleep or PD restart.

To keep the switch to secure messaging fast, the ACU re-adds the paired device with a short
**fast-connect window** (`AddDevice(..., skipConnectBackoff: TimeSpan.FromSeconds(3))`). A freshly
added device is not yet "connected", so the bus normally throttles it with a one-second offline
back-off between each secure channel handshake step, stretching establishment across a couple of
seconds and making the transition look like a reconnect. Because pairing just proved the PD is
present, the window lets the `CHLNG`/`CCRYPT`/`SCRYPT` handshake run at the 200 ms poll cadence
instead. The window is bounded, so the normal back-off resumes automatically, and it is opt-in. A
device added the usual way (pre-shared-key OSDP 3) behaves exactly as before.

The `Pairing_ThenOSDP3OnSameConnection_EstablishesInPlaceWithoutReconnect` and
`Pairing_ThenOSDP3WithFastConnectWindow_EstablishesPromptly` integration tests cover this live path.

## 3. Cryptographic Primitives

| Primitive | Algorithm | Sizes (bytes) |
|---|---|---|
| Key encapsulation | ML-KEM-768 (FIPS 203) | seed 64, public key 1184, ciphertext 1088, shared secret 32 |
| Signatures | ML-DSA-44 (FIPS 204), deterministic | seed 32, public key 1312, signature 2420 |
| Key derivation | HKDF-SHA256 (RFC 5869) | 32-byte outputs |
| Transcript hash | SHA-256 | 32 |
| Key confirmation | HMAC-SHA256 | 32 |

All primitives are provided by BouncyCastle on every target framework for a single deterministic
code path. ML-DSA signing is deterministic so demonstration certificates and test vectors are
reproducible.

## 4. X.509 Certificate Profile

Devices present a standard X.509 v3 certificate (RFC 5280) in DER, with an ML-DSA-44 key and
signature encoded as RFC 9881 specifies:

```
Certificate
  tbsCertificate
    version              v3
    serialNumber         positive INTEGER, at most 20 bytes
    signature            id-ml-dsa-44 (2.16.840.1.101.3.4.3.17), parameters absent
    issuer               the CA's subject name, or the subject itself for self-signed
    validity             UTCTime through 2049, GeneralizedTime from 2050
    subject              O = manufacturer, CN = model, serialNumber = serial number (802.1AR)
    subjectPublicKeyInfo id-ml-dsa-44, BIT STRING holding the raw 1312-byte key
    extensions           authorityKeyIdentifier (CA-issued only)
                         keyUsage = digitalSignature (critical)
  signatureAlgorithm     id-ml-dsa-44, parameters absent
  signatureValue         ML-DSA-44.Sign(issuerPrivateKey, tbsCertificate), 2420 bytes
```

- **Signature**: pure ML-DSA-44 with an empty context over the DER `tbsCertificate`, with no
  additional prefix. OSDP.Net signs deterministically; verifiers accept either variant.
- **Strict parsing**: only DER is accepted. A receiver rejects any other algorithm, duplicate
  extensions, unknown critical extensions, CA certificates presented as a device, a `keyUsage`
  without `digitalSignature`, and trailing bytes. Unknown non-critical extensions and other subject
  attributes are ignored. All extensions are optional on receipt.
- **Identity fields**: each value is at most 64 characters. `serialNumber` is a PrintableString, so
  it is limited to letters, digits, spaces and `' ( ) + , - . / : = ?`. O and CN are UTF8String, or
  PrintableString on receipt. A blank field is left out, and at least one must be present.
- **Thumbprint** = SHA-256 of the full DER encoding, which is the standard certificate fingerprint
  (`openssl x509 -fingerprint -sha256`). Used for pinning and by-reference presentation.
- **CA trust**: the peer certificate must name the CA certificate's subject as its issuer, match its
  subject key identifier when both certificates carry one, and be signed by its key. Only the device
  certificate is sent, so it must be issued directly by the trusted CA; intermediate CAs are not
  supported.
- **Self-signed** certificates have identical issuer and subject names and are signed by the subject
  key; a peer trusts them by pinning their thumbprint.
- **Demonstration CA**: `CertificateAuthority.Demo()` is derived from the fixed 32-byte seed
  `40 41 … 5F` (identical to the well-known OSDP 3 demo key which is never use in production). It lets a demo
  ACU and PD trust each other with no configuration. Its CA certificate is also fixed (serial 1,
  valid from 2020-01-01 to 9999-12-31).

## 5. Handshake Protocol

Three messages plus a result, ACU = initiator, PD = responder. `||` is concatenation.

```
Message 1  (ACU -> PD)
  version(1)=0x01 | suite(1)=0x01 | nonce_A(16) | ek_A(1184 ML-KEM encaps key)
  | credType_A(1) | cred_A            ; credential: DER certificate (0) or 32-byte thumbprint (1)

Message 2  (PD -> ACU)
  core = [ nonce_P(16) | ct(1088 ML-KEM ciphertext) | credType_P(1) | cred_P ]
  sig_P(2420) = ML-DSA-44.Sign(sk_P, "OSDP-PAIR-v1-msg2" || TH2)
  mac_P(32)   = HMAC-SHA256(K_m2, TH2)

Message 3  (ACU -> PD)
  sig_A(2420) = ML-DSA-44.Sign(sk_A, "OSDP-PAIR-v1-msg3" || TH3)
  mac_A(32)   = HMAC-SHA256(K_m3, TH3)

Result     (PD -> ACU)
  status(1)   ; 0x00 success, 0x01 auth-fail, 0x02 persist-fail, 0x03 policy, 0x04 protocol
  mac_R(32)   = HMAC-SHA256(K_m4, TH4)   ; present only on success
```

A PD answers any version it does not implement with `Result(protocol)`.

Mutual authentication:

- The **PD** validates `cred_A` against its trust anchor when processing message 1, and verifies
  `sig_A` over TH3 in message 3.
- The **ACU** validates `cred_P` against its trust anchor and verifies `sig_P` over TH2 in message 2.
- The **MACs** prove possession of the ML-KEM shared secret: signatures bind identity, MACs bind the
  key. The PD encapsulates to `ek_A` (producing `ct` and the shared secret); the ACU decapsulates
  `ct`. A wrong or corrupted ciphertext yields a different shared secret (ML-KEM implicit rejection),
  which is caught when `mac_P` fails to verify.

Neither side commits the SCBK until the final confirmation: the PD commits only after persisting the
key and sending `status = success`; the ACU commits only after verifying `mac_R`.

## 6. Transcript and Key Schedule

```
TH1 = SHA-256(message1_wire_bytes)          ; includes the 1-byte message type tag
TH2 = SHA-256(TH1 || message2_core_bytes)   ; core = the CBOR array above, minus sig_P and mac_P
TH3 = SHA-256(TH2 || sig_P || mac_P)
TH4 = SHA-256(TH3 || sig_A || mac_A)

ss   = ML-KEM-768 shared secret (32 bytes)
PRK  = HKDF-Extract(salt = TH2, ikm = ss)
K_m2 = HKDF-Expand(PRK, "osdp-pair confirm2", 32)
K_m3 = HKDF-Expand(PRK, "osdp-pair confirm3", 32)
K_m4 = HKDF-Expand(PRK, "osdp-pair confirm4", 32)

SCBK = HKDF-Expand(HKDF-Extract(salt = TH4, ikm = ss), "osdp-pair scbk", 32)
```

The SCBK is bound to TH4, which covers the full transcript (both nonces, both certificates, both
signatures and confirmation MACs), so the derived key is unique to this exact pairing.

## 7. Transport and Framing

Pairing rides two experimental application-level commands, sent in cleartext:

| Code | Name | Direction |
|---|---|---|
| `0xB0` | osdp_PAIR | ACU -> PD (command) |
| `0x8A` | osdp_PAIRR | PD -> ACU (reply) |

> Codes `0xB0` / `0x8A` avoid the OSDP 3.0 PIV draft's tentative command block (`0xA6`–`0xAF`) and
> reply block (`0x84`–`0x89`). They are experimental and not SIA-assigned.

Each pairing message is fragmented using the same little-endian multi-part framing as osdp_CRAUTH /
osdp_CRAUTHR:

```
osdp_PAIR payload:              osdp_PAIRR payload:
  totalSize    (2, LE)            wholeMessageLength (2, LE)
  offset       (2, LE)            offset             (2, LE)
  fragmentSize (2, LE)            lengthOfFragment   (2, LE)
  fragment bytes                  data
```

The reassembled payload is `messageType(1) || CBOR body`, where messageType is 0x01–0x04. The PD
acknowledges each inbound fragment; once a message is complete it runs the responder state machine
and queues the fragmented response for delivery on subsequent polls (the ACU sets the bus into
fast-poll multipart mode during the exchange). A message-1 first fragment always resets the PD
session (retry-friendly); a 30-second inactivity timeout discards a stalled session.

Approximate sizes: message 1 ≈ 5.2 KB, message 2 ≈ 7.6 KB, message 3 ≈ 2.5 KB, result ≈ 60 B. On
TCP/loopback the full exchange completes in under two seconds. Measured over RS-485, it takes about
4 seconds at 115200 baud and 25 seconds at 9600 baud.

## 8. Failure Handling

| Condition | Behavior |
|---|---|
| PD not configured for pairing | NAK (Unknown Command Code); ACU raises `PairingException(NotSupported)` |
| Peer certificate rejected by trust anchor | Verifying side aborts; ACU raises `PeerCertificateRejected` |
| Peer signature / MAC invalid | PD returns `Result(auth-fail)`; ACU raises the reported status |
| ML-KEM shared-secret mismatch | Caught by `mac_P` verification failure |
| PD persistence callback fails | PD returns `Result(persist-fail)`; neither side commits the key |
| Re-pairing while `RePairingPolicy.Deny` and a key exists | PD returns `Result(policy)` |
| Out-of-order or malformed message | `Result(protocol)` / `PairingException(ProtocolError)` |

## 9. Test Vectors

All values hexadecimal. These are asserted by the unit tests and guard against cryptographic-library
changes.

### 9.1 Demonstration CA

```
Demo CA seed  = 40 41 42 43 44 45 46 47 48 49 4A 4B 4C 4D 4E 4F
                50 51 52 53 54 55 56 57 58 59 5A 5B 5C 5D 5E 5F

SHA-256(demo CA ML-DSA-44 public key) =
  6C1C65071979225A139B3EC84688E2688EC30FABE8CC510CB688BC435F2D3CB9

SHA-256(demo CA certificate, DER) =
  032A6E033750E07636A27B3B066CA1B976E9EB1AE681A48E6011DDF072B19BD4

Device certificate issued by the demo CA:
  device key seed = 11 12 .. 30     serialNumber = 10 20 30 40 50 60 70 80
  subject         = O=ACME Access, CN=AR-200, serialNumber=SN-0001
  validity        = 1700000000 .. 2000000000 (Unix seconds)
SHA-256(device certificate, DER) =
  3581B156B0DB9917D1FFB26F654DFD0A26BB178020AC651249841BEC50FAE1B8
```

### 9.2 ML-KEM public key (seed 0x00..0x3F)

```
SHA-256(ML-KEM-768 public key) =
  0B7934C83125C788995E2BA6BD761E33046B3E40571BE53E023309A29F398CC9
```

### 9.3 HKDF (RFC 5869 Test Case 1, SHA-256)

```
IKM  = 0B x22   salt = 000102030405060708090A0B0C   info = F0F1F2F3F4F5F6F7F8F9   L = 42
PRK  = 077709362C2E32DF0DDC3F0DC47BBA6390B6C73BB50F9C3122EC844AD7C2B3E5
OKM  = 3CB25F25FAACD57A90434F64D0362F2A2D2D0A90CF1A5A4C5DB02D56ECC4C5BF34007208D5B887185865
```

### 9.4 Key schedule (fixed inputs)

```
ss  = 00 01 .. 1F    TH2 = 20 21 .. 3F    TH4 = 40 41 .. 5F

K_m2 = 94151F36DE9FEB1CC8C74D7D846FBE5EA7C5CA7FC18979623D94C890ECEAD7AB
K_m3 = BA43E76D8870ED58D77636D397D7D722513E879026A3021F6FDD07C023384829
K_m4 = E542E59444C0776CE69DEA4FABC862F2ABD6782A3B7D7297F7E5F418D5DDF87A
SCBK = 8EAF7FD9DE1332FD2F3F18378B8AFB81E90E83238BA324CB7BDC3F38146835D4
```

The end-to-end SCBK of a live exchange is not a fixed vector because ML-KEM encapsulation is
randomized; conformance is instead verified by (a) the deterministic key schedule above and (b) the
ACU and PD independently deriving identical SCBKs.

## 10. API Usage

```csharp
// Shared trust: a demo CA both sides trust (production supplies its own CA / trust anchor).
var ca = CertificateAuthority.Demo();

// ACU side
var acuConfig = new PairingConfiguration(
    PairingCredentials.Generate(new DeviceIdentity("ACME Controllers", "ACU-9", "ACU-0001"), ca),
    PairingTrustAnchor.FromCa(ca));

panel.AddDevice(connectionId, address, useCrc: true, useSecureChannel: false); // cleartext

// Optional IProgress<PairingProgress> drives a progress bar over the ~4s exchange.
var progress = new Progress<PairingProgress>(p =>
    Console.WriteLine($"{p.Stage}: {p.Fraction:P0}"));
PairingResult result = await panel.PairDevice(connectionId, address, acuConfig, progress: progress);

// Re-add under OSDP 3. The fast-connect window lets the handshake run at poll speed instead of the
// per-step offline back-off, since pairing just proved the PD is present.
panel.AddDevice(connectionId, address, true, true, result.Scbk, SecureChannelVersion.OSDP3,
    skipConnectBackoff: TimeSpan.FromSeconds(3)); // OSDP 3

// To trust a CA you do not hold the key for, load its certificate (DER or PEM):
// PairingTrustAnchor.FromCaCertificate(File.ReadAllBytes("site-ca.pem"))

// PD side (on the DeviceConfiguration)
config.RequireSecurity = false;                             // pairing runs in cleartext
config.SecureChannelVersion = SecureChannelVersion.OSDP3;
config.SecurityKey = new byte[32];                          // placeholder until pairing sets the key
config.Pairing = new PairingConfiguration(
    PairingCredentials.Generate(new DeviceIdentity("ACME Access", "AR-200", "PD-0001"), ca),
    PairingTrustAnchor.FromCa(ca))
{
    // The callback receives the full PairingResult (derived SCBK plus the authenticated peer
    // identity/certificate), so the PD can report who it paired with. Return true once stored.
    OnScbkEstablished = async (pairingResult, ct) =>
    {
        await PersistScbk(pairingResult.Scbk);
        Log($"Paired with {pairingResult.PeerIdentity}");
        return true;
    }
};
```

Leaving `DeviceConfiguration.Pairing` null keeps the device symmetric-only. The PD activates the
derived key on its running OSDP 3 channel in place after the exchange (see
[Section 2](#deterministic-cleartext-to-osdp-3-handoff-single-connection)), so no PD restart is needed.

## 11. Console Demonstration

1. **PDConsole**: choose **Device → Activate** and, in the activation dialog, set **Security** to
   **Pairing (asymmetric)** (optionally supply a device **Seed** for a reproducible identity), then
   start. The mode can also be preset via `Security.SecureChannelMode = "Pairing"` in
   `appsettings.json`. The PD listens in cleartext and waits for a pairing exchange; its Device Status
   shows `Security: Pairing`.
2. **ACUConsole**: start a connection, then choose **Devices → Pair (Asymmetric)** and select the
   device. A progress dialog shows the exchange advancing to 100%.
3. On success: the ACUConsole logs the authenticated PD identity and certificate thumbprint and
   switches the device to OSDP 3 with the derived key; the PDConsole logs a pairing entry with the ACU
   identity/thumbprint and its Device Status flips to `Security: Secure`. The OSDP 3 secure channel then
   establishes in place over the same link, and subsequent traffic is AES-256-GCM encrypted.

## 12. Implementation Checklist

- [ ] ML-KEM-768 encapsulate / decapsulate; deterministic seeded keygen for tests
- [ ] ML-DSA-44 deterministic sign / verify; seeded keygen (demo CA reproducibility)
- [ ] HKDF-SHA256 (RFC 5869) extract and expand
- [ ] Canonical CBOR writer/reader (definite lengths, shortest integer form)
- [ ] X.509 DER encode and strict parse, ML-DSA-44 signature over the TBS, SHA-256 thumbprint
- [ ] Trust anchor validation: CA certificate (issuer name, key identifier, signature) and pinned-thumbprint modes
- [ ] Message 1–3 and Result encode/parse with the message-type tag
- [ ] Transcript hashes TH1–TH4 and the HKDF key schedule
- [ ] ACU state machine: create msg1 → process msg2 → process result
- [ ] PD state machine: process msg1 → process msg3 → build result after persistence
- [ ] osdp_PAIR (0xB0) / osdp_PAIRR (0x8A) fragmentation and reassembly
- [ ] Opt-in gating: NAK pairing when unconfigured; keep symmetric-only OSDP 3 unchanged
- [ ] Re-pairing policy and 30-second session timeout
