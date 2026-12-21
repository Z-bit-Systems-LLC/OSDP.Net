# Plan: Switch pairing certificates from C509 to X.509 (ML-DSA-44)

## Decisions
- Drop C509 completely: no dual support, no C509 credential type, no C509 code left behind. Pairing is experimental, so bump the message 1 version byte to 2; a C509-only peer then fails with a clear protocol error.
- Profile: X.509 v3 DER with an ML-DSA-44 key and signature per RFC 9881 (OID 2.16.840.1.101.3.4.3.17, no parameters). Pure ML-DSA, empty context, signed over the DER TBS; the "OSDP-C509-v1" prefix goes away.
- Subject maps DeviceIdentity to O = manufacturer, CN = model, serialNumber = serial (802.1AR). Issuer is the CA's subject name, or the subject itself when self-signed.
- Extensions: authority key identifier plus critical keyUsage(digitalSignature); reject any unknown critical extension. Measured cost is about +173 bytes per certificate.
- Leaf certificate only; intermediate CA chains stay out of scope.
- Thumbprint stays SHA-256 of the whole encoding, which becomes the standard SHA-256 fingerprint.

## OSDP.Net (feature/osdp3)
- Replace C509Certificate with an X.509 certificate class built and parsed with System.Formats.Asn1 under a strict profile (DER only, minimal lengths, known OIDs). Keep BouncyCastle for ML-DSA.
- Not X509Certificate2: net8.0 and netstandard2.0 have no ML-DSA, and net10 depends on OS support.
- Add the System.Formats.Asn1 package reference for netstandard2.0.
- CertificateAuthority issues X.509 leaf certificates and exposes its own self-signed CA certificate; Demo() stays deterministic.
- PairingTrustAnchor: add FromCaCertificate (DER or PEM) that checks the issuer name and authority key identifier; keep the pinned-thumbprint mode.
- Update PairingCredentials, PairingPeer, PairingResult, PairingMessages, both pairing sessions, and the identity/thumbprint display in ACUConsole and PDConsole.
- Tests: round trip; reject BER, non-minimal lengths, wrong OIDs, unknown critical extensions and expired certificates; regenerate the fixed vectors.
- Interop tests: parse a certificate built by .NET 10's CertificateRequest, and check the demo CA and leaf certificates with `openssl verify` (OpenSSL 3.5+).

## OSDP-Embedded (OSDP 3 branch)
- Replace the CBOR codec in core/src/pair/cert.c with a small strict DER reader and writer in core. No wolfSSL ASN dependency; the port layer stays crypto-only.
- Raise OSDP_C509_TBS_MAX from 1536 to 2048 (the X.509 TBS is about 1.58 KB with extensions).
- Verify the signature directly over the aliased TBS bytes and drop the domain-prefix copy buffer on the stack.
- OSDP_PAIR_MSG_MAX (8192) and OSDP_PAIR_CORE_MAX (6144) still fit; message 2 grows to about 7.6 KB.
- Rename the osdp_c509_* API and update test_pair_cert.c and test_pair_interop.c. Regenerate osdp_net_acu_cert.h from .NET.
- osdp-pair-provision emits DER and reissues certificates from existing seed keys.

## Integration and docs
- Regenerate pair_credentials.h for the OSDP3-Harness pd-mock. Run LiveHarness pairing between .NET and embedded over TCP and on the RS-485 bench at 9600 baud, and compare the time against the 15–20 s baseline.
- Update pairing-overview.md sections 4, 5, 7, 9 and 12 and the embedded pairing-design.md; record the change for the TSC pairing proposal.
- Provisioned PDs keep their seed keys; only their certificates are reissued.
- Before pushing: full dotnet test, jb inspectcode with 0 warnings, and the embedded ctest suite.
