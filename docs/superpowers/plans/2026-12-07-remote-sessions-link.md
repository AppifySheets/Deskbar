# Remote sessions, step 2: the link and its settings. Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

[Deskbar task 4c1efc97](https://deskbar.app/task#4c1efc97-d0cb-4f82-8983-e4449015a749)

**Goal:** Two Deskbars, this PC (client) and an always-on Windows server, pair once with a one-time code and then hold a pinned TLS WebSocket link with a heartbeat. Manage on each side shows the link. No sessions travel yet.

**Architecture:** Everything that speaks the protocol lives in `Deskbar.Core/Remote` (net10.0, no WPF, no Windows-only API), so a Linux host can reuse it later. The server listens with `TcpListener` + `SslStream` + a hand-made HTTP upgrade + `WebSocket.CreateFromStream`; the client dials with `ClientWebSocket` and checks the certificate against the pinned fingerprint. Secrets go through an `ISecretStore` interface; the App implements it with DPAPI. The App owns one `RemoteLinkHost` that starts and stops the server and client from `AppState` and feeds Manage and the control pipe.

**Tech Stack:** .NET 10, System.Net.WebSockets, System.Net.Security, System.Security.Cryptography, System.Text.Json, System.Reactive, CSharpFunctionalExtensions, xunit.

**Spec:** [docs/superpowers/specs/2026-12-07-remote-sessions-design.md](../specs/2026-12-07-remote-sessions-design.md), section "Roles and the link", and "Order of work" step 2.

## Global Constraints

- Role switch label, verbatim: "Run Claude sessions for another PC". Server folder setting: "Root folder for remote work". Client folder setting: "Root folder for my repos".
- The client always dials the server, never the other way.
- Heartbeat every 20 s on both sides while connected.
- The link listens only on the private interface the user picks; default is the Tailscale address when there is one. Never bind `0.0.0.0` or `::`.
- A protocol version mismatch refuses the link with a clear message.
- One client per server for now; the client-key file holds a list, so more can come later.
- This PC never sends a Claude credential. Nothing in this step touches Claude at all.
- Repo rules (CLAUDE.md): Rx over events; `Result`/`Result<T>` for expected failures, exceptions only for the impossible; expression-bodied members; `var`; immutable records with the narrowest setters; ample comments that say why. No real people's names in code, tests or commits.
- A PR never touches the version. The PR body has a `## Release notes` section written for users.
- Tests: Core tests run anywhere: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Deskbar.Core.Tests.Remote"`. Windows tests only through `pwsh scripts/test-hidden.ps1`, never on the user's desktop. Before the PR: `dotnet build -c Release -warnaserror`.

### My calls (not in the spec; change them here if they are wrong)

- Default port `47821`. Pairing code: 10 characters of Crockford base32 shown as `XXXXX-XXXXX`, valid 10 minutes, one use, 5 wrong tries lock it.
- The peer is dropped after 60 s with nothing heard (three missed heartbeats). The client redials after 2 s, doubling to at most 60 s.
- The server certificate is ECDSA P-256, self-signed, valid 20 years, subject `CN=Deskbar link`.
- Secrets live as DPAPI (CurrentUser) files under `%APPDATA%\Deskbar\remote\`: `link-server-cert.bin`, `link-client-keys.bin`, `link-pairing.bin`.
- "Root folder for my repos" is the existing `AppState.ReposFolder`, now editable in Manage. Creating a workspace still moves it as today.
- The pairing message proves the code without sending it: `HMAC-SHA256(key: normalized code, data: the certificate fingerprint the client saw)`. A man in the middle shows a different certificate, so its proof fails on the real server.
- A machine may be server and client at once. Both parts are independent.

## Review Focus

1. Windows SChannel refuses a certificate whose key came straight from `CertificateRequest` (an ephemeral key) when `SslStream` authenticates as server. The cert must be reloaded from PFX bytes. Pinned by `Loopback_pairs_then_connects` in Task 5, which uses `LinkCertificate.LoadOrCreate`, never a raw `CreateSelfSigned`.
2. This PC sleeps and wakes with a half-open socket. The client must notice within the silence limit and redial. Pinned by `Client_notices_a_silent_server_and_redials` in Task 5.
3. Guessing codes. After 5 wrong proofs even the right code is refused until a new one is shown. Pinned by `Five_wrong_proofs_lock_the_window` in Task 1 and `Loopback_wrong_code_is_refused` in Task 5.
4. The server's Deskbar was reset and made a new certificate. The client must say so and stop, not retry silently forever. Pinned by `Client_refuses_a_changed_certificate` in Task 5.
5. Turning the role off frees the port, and turning it on again binds again. Pinned by `Server_frees_its_port_when_disposed` in Task 5.

---

## File Structure

Core, `src/Deskbar.Core/Remote/` (namespace `Deskbar.Core.Remote`):

| File | Responsibility |
|---|---|
| `PairingCode.cs` | Make, normalize and format codes; `PairingWindow` (expiry, tries, one use); `PairingProof` (HMAC). |
| `LinkMessages.cs` | Protocol number, the message records, JSON in and out. |
| `WebSocketUpgrade.cs` | Read the client's HTTP upgrade request and write the 101 answer. |
| `LinkCertificate.cs` | Create, load and fingerprint the server certificate. |
| `LinkEndpoint.cs` | Parse `host[:port]`; pick listen addresses (`ListenAddresses`). |
| `LinkSecrets.cs` | `ISecretStore`; `Pairing` and `ClientKeys` records stored through it. |
| `LinkStatus.cs` | `LinkState`, `LinkStatus`, `LinkTimings`, `LinkStatusText`. |
| `LinkServer.cs` | Listen, accept, pair, authenticate, heartbeat, publish status. |
| `LinkClient.cs` | Pair, dial with the pinned certificate, heartbeat, redial, publish status. |
| `IRemoteLink.cs` | What Manage and the control pipe need from the App's link host. |

Core, changed: `Persistence/AppState.cs`, `WorkspaceManager.cs`, `Control/RemoteControl.cs`, `Control/RemoteControl.Remote.cs` (new partial), `Control/ControlUsage.cs`.

App, `src/Deskbar.App/Remote/`: `DpapiSecretStore.cs`, `RemoteLinkHost.cs`. Changed: `App.xaml.cs`, `ManageWindow.xaml`, `ManageWindow.Remote.cs` (new partial).

Tests: `tests/Deskbar.Core.Tests/Remote/*Tests.cs`, `tests/Deskbar.Core.Tests/Control/RemoteControlRemoteTests.cs`, `tests/Deskbar.Windows.Tests/Remote/DpapiSecretStoreTests.cs`.

Docs: `docs/features/manage.md`.

---

### Task 1: Pairing codes, the pairing window and the proof

**Files:**
- Create: `src/Deskbar.Core/Remote/PairingCode.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/PairingCodeTests.cs`

**Interfaces:**
- Produces:
  - `public static class PairingCode { string New(); Maybe<string> Normalize(string typed); string Format(string normalized); }`. `New` returns 10 normalized characters from `RandomNumberGenerator`. `Normalize` uppercases, drops spaces and dashes, maps `O`→`0`, `I` and `L`→`1`, and returns `Maybe.None` unless exactly 10 Crockford characters remain. `Format` inserts a dash after 5.
  - `public sealed class PairingWindow(string code, DateTimeOffset until)` with `Result Check(byte[] proof, byte[] fingerprint, DateTimeOffset now)`. Failure texts, exactly: `"expired"`, `"locked"`, `"code"`, `"used"`.
  - `public static class PairingProof { byte[] Of(string normalizedCode, byte[] fingerprint); bool Matches(byte[] proof, string normalizedCode, byte[] fingerprint); }`. `Matches` uses `CryptographicOperations.FixedTimeEquals`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void A_new_code_is_ten_crockford_characters() =>
    Assert.Matches("^[0-9A-HJKMNP-TV-Z]{10}$", PairingCode.New());

[Theory]
[InlineData("abcde-fghjk", "ABCDEFGHJK")]
[InlineData("ABCDE FGHJK", "ABCDEFGHJK")]
[InlineData("o1lI0-ABCDE", "01110ABCDE")]
public void Typed_codes_normalize(string typed, string expected) =>
    Assert.Equal(expected, PairingCode.Normalize(typed).Value);

[Theory] [InlineData("")] [InlineData("ABCDE")] [InlineData("ABCDE-FGHJKX")] [InlineData("ABCDE-FGHJU")]
public void Malformed_codes_do_not_normalize(string typed) => Assert.True(PairingCode.Normalize(typed).HasNoValue);

[Fact] public void A_code_formats_with_a_dash() => Assert.Equal("ABCDE-FGHJK", PairingCode.Format("ABCDEFGHJK"));

// Window: code "ABCDEFGHJK", fingerprint F = [1,2,3], until = T0 + 10 min.
[Fact] public void The_right_proof_opens_the_window_once()   // Check(Of(code,F)) succeeds, the second Check fails with "used"
[Fact] public void A_proof_for_another_fingerprint_fails()    // Check(Of(code,[9,9,9]), F) fails with "code"
[Fact] public void An_expired_window_refuses_the_right_proof() // now = until + 1 s, fails with "expired"
[Fact] public void Five_wrong_proofs_lock_the_window()       // 5 wrong, then the right one fails with "locked"
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.PairingCodeTests"`
Expected: build error, `PairingCode` does not exist.

- [ ] **Step 3: Implement `PairingCode`, `PairingWindow` and `PairingProof` as in Interfaces**

The window counts a wrong try before it checks the lock, so the sixth call is `"locked"` whatever it carries. `"used"` wins over everything once the window has opened.

- [ ] **Step 4: Run the tests and see them pass**

Run: same command. Expected: all pass.

- [ ] **Step 5: Commit**: `feat: pairing codes and proof for the remote link`

---

### Task 2: Messages and the WebSocket upgrade

**Files:**
- Create: `src/Deskbar.Core/Remote/LinkMessages.cs`, `src/Deskbar.Core/Remote/WebSocketUpgrade.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/LinkMessagesTests.cs`, `tests/Deskbar.Core.Tests/Remote/WebSocketUpgradeTests.cs`

**Interfaces:**
- Produces:
  - `public static class LinkProtocol { public const int Version = 1; public const string Path = "/deskbar-link"; }`
  - `[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]` abstract record `LinkMessage`, with these derived records and discriminators:
    - `PairRequest(int Protocol, string Proof, string Machine, string AppVersion)` → `"pair"`. `Proof` is base64.
    - `PairGranted(Guid ServerId, string Machine, string AppVersion, string ClientKey)` → `"paired"`. `ClientKey` is base64 of 32 random bytes.
    - `Hello(int Protocol, string ClientKey, string Machine, string AppVersion)` → `"hello"`
    - `Welcome(Guid ServerId, string Machine, string AppVersion)` → `"welcome"`
    - `Refused(string Reason, int Protocol, string Machine)` → `"refused"`. Reason is one of `protocol`, `key`, `code`, `expired`, `locked`, `used`, `busy`.
    - `Ping(DateTimeOffset At)` → `"ping"`
  - `public static class LinkJson { string Write(LinkMessage m); Result<LinkMessage> Read(string json); }`. Camel-case property names. `Read` fails with `"unreadable message"` on bad JSON or an unknown `type`, never throws.
  - `public static class WebSocketUpgrade { Result<string> ReadKey(string requestHead); string Answer(string key); }`. `ReadKey` takes the request up to the blank line and checks `GET <LinkProtocol.Path> HTTP/1.1`, `Upgrade: websocket` and `Sec-WebSocket-Version: 13` (header names case-insensitive). `Answer` returns the full `101 Switching Protocols` head ending in `\r\n\r\n`, with `Sec-WebSocket-Accept` = base64(SHA-1(key + `258EAFA5-E914-47DA-95CA-C5AB0DC85B11`)).

- [ ] **Step 1: Write the failing tests**

```csharp
// LinkMessagesTests
[Fact] public void Every_message_survives_a_round_trip()   // one instance of each record: Read(Write(m)).Value == m
[Fact] public void The_type_comes_first_and_in_camel_case() =>
    Assert.StartsWith("{\"type\":\"ping\",\"at\":", LinkJson.Write(new Ping(DateTimeOffset.UnixEpoch)));
[Fact] public void An_unknown_type_is_a_failure_not_a_throw() =>
    Assert.Equal("unreadable message", LinkJson.Read("{\"type\":\"nope\"}").Error);
[Fact] public void Garbage_is_a_failure_not_a_throw() => Assert.True(LinkJson.Read("not json").IsFailure);

// WebSocketUpgradeTests. The key and accept value are RFC 6455 section 1.3's own example.
[Fact] public void The_answer_carries_the_rfc_accept_value() =>
    Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGJRzzhZRbK+xOo=\r\n", WebSocketUpgrade.Answer("dGhlIHNhbXBsZSBub25jZQ=="));
[Fact] public void A_proper_request_gives_its_key()   // GET /deskbar-link HTTP/1.1, Host, Upgrade: websocket, Connection: Upgrade, Sec-WebSocket-Key, Sec-WebSocket-Version: 13 → key
[Fact] public void A_request_for_another_path_is_refused()      // GET / → failure
[Fact] public void A_request_without_a_key_is_refused()         // no Sec-WebSocket-Key → failure
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.LinkMessagesTests|FullyQualifiedName~Remote.WebSocketUpgradeTests"`
Expected: build errors for the missing types.

- [ ] **Step 3: Implement both files as in Interfaces**

- [ ] **Step 4: Run the tests and see them pass**

- [ ] **Step 5: Commit**: `feat: remote link messages and WebSocket upgrade`

---

### Task 3: Certificate, endpoints and listen addresses

**Files:**
- Create: `src/Deskbar.Core/Remote/LinkCertificate.cs`, `src/Deskbar.Core/Remote/LinkEndpoint.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/LinkCertificateTests.cs`, `tests/Deskbar.Core.Tests/Remote/LinkEndpointTests.cs`

**Interfaces:**
- Produces:
  - `public static class LinkCertificate { byte[] NewPfx(); X509Certificate2 Load(byte[] pfx); byte[] Fingerprint(X509Certificate cert); string Show(byte[] fingerprint); }`. `NewPfx` makes the ECDSA P-256 self-signed `CN=Deskbar link` certificate valid 20 years and exports it as PFX with no password. `Load` uses `X509CertificateLoader.LoadPkcs12` (this reload is what SChannel needs). `Fingerprint` is SHA-256 of `cert.GetRawCertData()`. `Show` is uppercase hex in pairs joined by `:`, for display.
  - `public sealed record LinkEndpoint(string Host, int Port) { public const int DefaultPort = 47821; static Result<LinkEndpoint> Parse(string text); override string ToString(); }`. Accepts `host`, `host:port`, `a.b.c.d:port`, `[ipv6]:port` and a bare IPv6 address. Ports must be 1 to 65535. `ToString` brackets IPv6.
  - `public static class ListenAddresses { IReadOnlyList<IPAddress> Candidates(IEnumerable<(string Interface, IPAddress Address)> found); Maybe<IPAddress> Default(IReadOnlyList<IPAddress> candidates); IEnumerable<(string, IPAddress)> OnThisMachine(); }`.
    - Candidates keep IPv4 in 10/8, 172.16/12, 192.168/16 and 100.64/10 (Tailscale's range), and IPv6 in fd7a:115c:a1e0::/48 (Tailscale's). They drop everything else, loopback and 169.254/16 included.
    - Default is the first 100.64/10 address, else the first fd7a:115c:a1e0::/48, else the first private IPv4.
    - `OnThisMachine` reads `NetworkInterface.GetAllNetworkInterfaces()` for interfaces that are up.

- [ ] **Step 1: Write the failing tests**

```csharp
// LinkCertificateTests
[Fact] public void A_reloaded_certificate_keeps_its_fingerprint_and_key()   // Load(NewPfx()) twice from the same bytes: same Fingerprint, HasPrivateKey true
[Fact] public void The_fingerprint_shows_as_colon_hex() =>
    Assert.Equal("01:AB:FF", LinkCertificate.Show([0x01, 0xAB, 0xFF]));

// LinkEndpointTests
[Theory]
[InlineData("100.101.1.2", "100.101.1.2", 47821)]
[InlineData("server:5000", "server", 5000)]
[InlineData("[fd7a:115c:a1e0::1]:5000", "fd7a:115c:a1e0::1", 5000)]
[InlineData("fd7a:115c:a1e0::1", "fd7a:115c:a1e0::1", 47821)]
public void Endpoints_parse(string text, string host, int port) => Assert.Equal(new LinkEndpoint(host, port), LinkEndpoint.Parse(text).Value);
[Theory] [InlineData("")] [InlineData("server:0")] [InlineData("server:70000")] [InlineData("server:x")]
public void Bad_endpoints_fail(string text) => Assert.True(LinkEndpoint.Parse(text).IsFailure);

[Fact] public void Tailscale_wins_the_default()          // [lan 192.168.1.5, ts 100.88.1.2] → 100.88.1.2
[Fact] public void Without_tailscale_the_lan_is_the_default()   // [192.168.1.5] → 192.168.1.5
[Fact] public void Loopback_public_and_link_local_are_never_candidates()  // [127.0.0.1, 8.8.8.8, 169.254.3.4, 10.0.0.2] → [10.0.0.2]
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.LinkCertificateTests|FullyQualifiedName~Remote.LinkEndpointTests"`
Expected: build errors.

- [ ] **Step 3: Implement both files as in Interfaces**

- [ ] **Step 4: Run the tests and see them pass**

- [ ] **Step 5: Commit**: `feat: link certificate, endpoints and listen addresses`

---

### Task 4: Secrets and the status text

**Files:**
- Create: `src/Deskbar.Core/Remote/LinkSecrets.cs`, `src/Deskbar.Core/Remote/LinkStatus.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/LinkSecretsTests.cs`, `tests/Deskbar.Core.Tests/Remote/LinkStatusTextTests.cs`

**Interfaces:**
- Produces:
  - `public interface ISecretStore { Result Save(string name, byte[] bytes); Maybe<byte[]> Load(string name); Result Delete(string name); }`. Names: `public static class SecretNames { ServerCertificate = "link-server-cert", ClientKeys = "link-client-keys", Pairing = "link-pairing"; }`.
  - `public sealed class MemorySecretStore : ISecretStore`. It lives in Core, because tests and the Linux host both need it.
  - `public sealed record Pairing(string Endpoint, string Fingerprint, string ClientKey, Guid ServerId, string ServerMachine)`. `Fingerprint` is base64. `static Maybe<Pairing> From(ISecretStore s)` and `Result SaveTo(ISecretStore s)`. Stored as JSON.
  - `public sealed record PairedClient(string KeyHash, string Machine, DateTimeOffset PairedAt)` and `public sealed record ClientKeys(IReadOnlyList<PairedClient> Clients)`. `KeyHash` is base64 SHA-256 of the key bytes. Members: `static ClientKeys From(ISecretStore s)` (empty when missing or unreadable), `Result SaveTo(ISecretStore s)`, `ClientKeys Pair(string machine, byte[] key, DateTimeOffset at)` (replaces any earlier client, per "one client for now"), and `Maybe<PairedClient> Find(byte[] key)` (fixed-time compare).
  - `public enum LinkState { Off, NotPaired, Listening, Connecting, Connected, Refused, Problem }`.
  - `public sealed record LinkStatus(LinkState State, string? Endpoint = null, string? PeerMachine = null, string? PeerVersion = null, DateTimeOffset? LastSeen = null, string? Problem = null)`.
  - `public sealed record LinkTimings(TimeSpan HeartbeatEvery, TimeSpan SilenceLimit, TimeSpan RetryFirst, TimeSpan RetryMax, TimeSpan PairingLife)` with `static LinkTimings Default = new(20 s, 60 s, 2 s, 60 s, 10 min)`.
  - `public static class LinkStatusText { string Describe(LinkStatus s, DateTimeOffset now); string Ago(DateTimeOffset then, DateTimeOffset now); }`.

Exact copy for `Describe`:

| State | Text |
|---|---|
| Off | `Off` |
| NotPaired | `Not paired with a server.` |
| Listening, no peer | `Listening on {Endpoint}. No PC paired yet.` |
| Listening, peer, LastSeen null | `Listening on {Endpoint}. {PeerMachine} has not connected yet.` |
| Listening, peer, LastSeen set | `Listening on {Endpoint}. {PeerMachine} last seen {Ago}.` |
| Connecting, no Problem | `Connecting to {Endpoint}…` |
| Connecting, Problem | `Connecting to {Endpoint}. Last try: {Problem}` |
| Connected | `Connected to {PeerMachine}, Deskbar {PeerVersion}. Last heard {Ago}.` |
| Refused | `Refused: {Problem}` |
| Problem | `{Problem}` |

`Ago`: under 60 s `just now`; under 60 min `{n} min ago`; under 48 h `{n} h ago`; else `{n} d ago`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void A_pairing_survives_the_store()      // SaveTo(memory) then From(memory) equals the original
[Fact] public void No_pairing_reads_as_none() => Assert.True(Pairing.From(new MemorySecretStore()).HasNoValue);
[Fact] public void Pairing_a_second_client_replaces_the_first()  // Pair("A",k1).Pair("B",k2): Find(k1) none, Find(k2) is "B"
[Fact] public void Only_the_hash_of_a_key_is_stored()  // the stored bytes do not contain base64(k)
[Theory] /* one InlineData per row of the copy table above */ public void Each_state_reads_as_specified(...)
[Theory] [InlineData(30, "just now")] [InlineData(600, "10 min ago")] [InlineData(7200, "2 h ago")] [InlineData(259200, "3 d ago")]
public void Ago_reads_plainly(int seconds, string expected) => ...
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.LinkSecretsTests|FullyQualifiedName~Remote.LinkStatusTextTests"`
Expected: build errors.

- [ ] **Step 3: Implement both files as in Interfaces**

- [ ] **Step 4: Run the tests and see them pass**

- [ ] **Step 5: Commit**: `feat: link secrets store and status text`

---

### Task 5: The server and the client

**Files:**
- Create: `src/Deskbar.Core/Remote/LinkServer.cs`, `src/Deskbar.Core/Remote/LinkClient.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/LinkLoopbackTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 1 to 4.
- Produces:
  - `public sealed record LinkIdentity(Guid MachineId, string Machine, string AppVersion)`.
  - `public sealed class LinkServer : IAsyncDisposable`:
    - `static Result<LinkServer> Start(IPAddress address, int port, LinkIdentity me, ISecretStore secrets, LinkTimings timings)`. Loads the certificate from `SecretNames.ServerCertificate`, or makes one with `LinkCertificate.NewPfx()` and saves it. Binds, starts accepting, and fails with `"{address}:{port} is in use or not on this machine: {message}"` when it cannot bind.
    - `int Port { get; }` is the bound port (tests pass 0).
    - `IObservable<LinkStatus> Status { get; }` is a `BehaviorSubject` that starts at `Listening`.
    - `(string Code, DateTimeOffset Until) NewPairingCode(DateTimeOffset now)` opens a new `PairingWindow` and closes any earlier one.
    - `Result Forget()` deletes `ClientKeys` and drops a connected client.
    - `byte[] Fingerprint { get; }`.
  - `public sealed class LinkClient : IAsyncDisposable`:
    - `LinkClient(LinkIdentity me, ISecretStore secrets, LinkTimings timings)`. It starts dialing at once when `Pairing.From(secrets)` has a value, and otherwise publishes `NotPaired`.
    - `IObservable<LinkStatus> Status { get; }`.
    - `Task<Result<Pairing>> Pair(LinkEndpoint endpoint, string typedCode)`. It normalizes the code first (failure `"That code is not 10 letters and digits."`), dials accepting any certificate, records the fingerprint it saw, sends `PairRequest`, and on `PairGranted` saves the `Pairing` and starts dialing normally.
    - `Result Unpair()` deletes the pairing, closes the link and publishes `NotPaired`.

Behaviour the tests pin (the implementer writes the bodies):
- **Server, per connection.** TLS as server, then read the request head up to `\r\n\r\n` (at most 8 KB, 10 s). `WebSocketUpgrade.ReadKey`, write `Answer`, then `WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = true })`. The first message must arrive within 10 s.
  - A `PairRequest` is checked against the open window with the server's own fingerprint. On success the server stores the key through `ClientKeys.Pair`, sends `PairGranted` and closes.
  - A `Hello` with a known key gets `Welcome`, and the connection becomes the connected client. A new authenticated client replaces an older connection.
  - Otherwise the server sends `Refused` with the reason and closes.
  - A protocol other than `LinkProtocol.Version` is refused with `"protocol"` before anything else is looked at.
- **Client, normal dial.** `ClientWebSocket` to `wss://{endpoint}{LinkProtocol.Path}`, with `Options.RemoteCertificateValidationCallback` returning true only when `LinkCertificate.Fingerprint(cert)` equals the pinned one, ignoring `SslPolicyErrors` (the certificate is self-signed on purpose).
  - The client sends `Hello`, then expects `Welcome` or `Refused`.
  - A changed certificate stops redialing and publishes `Refused` with `"The server's certificate changed. If Deskbar on the server was reset, pair again."`.
  - `Refused` `key` stops redialing with `"The server no longer knows this PC. Pair again."`.
  - `Refused` `protocol` stops redialing with `"{Machine} speaks link protocol {n}, this Deskbar speaks {LinkProtocol.Version}. Update the older Deskbar."`.
  - Anything else (no answer, reset, timeout) redials after `RetryFirst`, doubling up to `RetryMax`. It publishes `Connecting` with the problem `"No answer from {endpoint}. Is Deskbar running there with the role on, and does its firewall let Deskbar in?"` when the TCP connect fails.
- **Both sides once connected.** Send `Ping` every `HeartbeatEvery`. Any message received sets `LastSeen` and republishes `Connected`. Nothing heard for `SilenceLimit` aborts the socket: the server publishes `Listening` with the peer and its last-seen time, and the client publishes `Connecting` and redials.
- All socket work runs on the thread pool with `ConfigureAwait(false)`. Status is never published from a lock.

- [ ] **Step 1: Write the failing tests**

All tests use `IPAddress.Loopback`, port 0, `MemorySecretStore`, and fast timings `new LinkTimings(100 ms, 400 ms, 50 ms, 200 ms, 10 min)`. They wait on `Status` with `FirstAsync(s => ...).Timeout(5 s)`.

```csharp
[Fact] public async Task Loopback_pairs_then_connects()
// server.NewPairingCode; client.Pair(endpoint, code) succeeds; the client's store has a Pairing whose Fingerprint
// equals server.Fingerprint; both Status reach Connected; the client's PeerMachine/PeerVersion are the server's identity.
[Fact] public async Task Loopback_wrong_code_is_refused()           // Pair with another valid code → failure contains "code"; no Pairing stored
[Fact] public async Task Heartbeats_keep_last_seen_moving()          // after connect, LastSeen advances at least twice within 1 s
[Fact] public async Task Client_notices_a_silent_server_and_redials()
// connect, dispose the server: the client leaves Connected within ~SilenceLimit; start a new server on the same port with
// the same secrets: the client is Connected again without being told.
[Fact] public async Task Client_refuses_a_changed_certificate()
// pair, dispose server, clear ServerCertificate from the server's store, start again on the same port → client Refused, text as specified, no further dials
[Fact] public async Task A_forgotten_client_is_told_to_pair_again()  // pair, connect, server.Forget() → client Refused "The server no longer knows this PC. Pair again."
[Fact] public async Task Server_frees_its_port_when_disposed()      // Start, dispose, Start on the same port succeeds
[Fact] public async Task A_protocol_mismatch_is_refused_plainly()
// a raw ClientWebSocket (accepting the cert) sends Hello with Protocol 99 → receives Refused("protocol", 1, machine)
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.LinkLoopbackTests"`
Expected: build errors for `LinkServer` and `LinkClient`.

- [ ] **Step 3: Implement `LinkServer`**

- [ ] **Step 4: Implement `LinkClient`**

- [ ] **Step 5: Run the tests and see them pass, three times in a row** (timing tests must not flake)

Run: same command, three times. Expected: all pass every time.

- [ ] **Step 6: Commit**: `feat: remote link server and client over TLS WebSocket`

---

### Task 6: Settings in AppState and the control commands

**Files:**
- Modify: `src/Deskbar.Core/Persistence/AppState.cs` (near `ReposFolder`, line 389)
- Modify: `src/Deskbar.Core/WorkspaceManager.cs` (setters near `SetKeepManagerRunning`, line 4922)
- Create: `src/Deskbar.Core/Remote/IRemoteLink.cs`, `src/Deskbar.Core/Control/RemoteControl.Remote.cs`
- Modify: `src/Deskbar.Core/Control/RemoteControl.cs` (constructor parameter, dispatch rows), `src/Deskbar.Core/Control/ControlUsage.cs`
- Test: `tests/Deskbar.Core.Tests/Remote/RemoteSettingsTests.cs`, `tests/Deskbar.Core.Tests/Control/RemoteControlRemoteTests.cs`

**Interfaces:**
- Produces:
  - AppState, all defaulting so that old files load unchanged:
    - `bool RemoteServer`: the role switch.
    - `string? RemoteWorkRoot`.
    - `string? RemoteListenAddress`: null means `ListenAddresses.Default`.
    - `int? RemotePort`: null means `LinkEndpoint.DefaultPort`.
    - `Guid? MachineId`.
  - WorkspaceManager:
    - `Result SetRemoteServer(bool on)`.
    - `Result SetRemoteWorkRoot(string? path)` and `Result SetReposFolder(string? path)`. Both fail with `"Give a full path, like D:\\work."` unless `Path.IsPathFullyQualified`; null clears.
    - `Result SetRemoteListen(string? address, int? port)`. It fails with `"That is not an IP address."` or `"Use a port from 1024 to 65535."`.
    - `Guid MachineId()`. It returns the stored id, or makes, persists and returns one.
  - `public interface IRemoteLink { LinkStatus Server { get; } LinkStatus Client { get; } IObservable<Unit> Changed { get; } Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode(); Result BeginPair(string endpoint, string code); Result Unpair(); Result Forget(); }`
  - `RemoteControl` gains an optional `IRemoteLink? remote = null` constructor parameter, like `bookmarks:` and `tasks:`.
  - Commands, with their usage lines in `ControlUsage` under the section that holds `manager-keep`:
    - `remote [status]` returns JSON `{ "server": {state, endpoint, peer, peerVersion, lastSeen, text}, "client": {...} }`.
    - `remote server on|off`.
    - `remote code` returns JSON `{ code, endpoint, until }`.
    - `remote pair <endpoint> <code>` replies `Pairing with <endpoint>…` at once; the outcome shows in `remote status`.
    - `remote unpair`.
    - `remote forget`.
    - `remote root <path>|clear` sets the server's work root.
    - `remote repos <path>|clear` sets "Root folder for my repos".
    - Without an `IRemoteLink`, every link command fails with `"The remote link is not running in this process."`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void An_old_state_file_has_the_role_off()   // AppState deserialized from "{}" → RemoteServer false, RemotePort null
[Fact] public void A_relative_work_root_is_refused() => Assert.Equal("Give a full path, like D:\\work.", manager.SetRemoteWorkRoot("work").Error);
[Fact] public void The_machine_id_is_made_once()           // MachineId() twice → same Guid, and it is in State
[Fact] public void A_port_below_1024_is_refused()          // SetRemoteListen(null, 80) fails "Use a port from 1024 to 65535."
// RemoteControlRemoteTests, with a fake IRemoteLink recording calls:
[Fact] public void Remote_status_reports_both_sides()       // JSON has server.text and client.text from LinkStatusText
[Fact] public void Remote_pair_starts_pairing()             // ["remote","pair","100.1.2.3","ABCDE-FGHJK"] → fake saw BeginPair with those
[Fact] public void Remote_server_on_turns_the_role_on()     // State.RemoteServer true
[Fact] public void Without_a_link_the_commands_say_so()     // new RemoteControl(manager) + ["remote","code"] fails with the text above
```

- [ ] **Step 2: Run them and watch them fail**

Run: `dotnet test tests/Deskbar.Core.Tests --filter "FullyQualifiedName~Remote.RemoteSettingsTests|FullyQualifiedName~Control.RemoteControlRemoteTests"`
Expected: build errors.

- [ ] **Step 3: Add the AppState properties, with a comment on each naming the spec and this plan**

- [ ] **Step 4: Add the WorkspaceManager setters, in the `SetKeepManagerRunning` pattern (no-op when unchanged, else `Persist`)**

- [ ] **Step 5: Add `IRemoteLink`, the command partial, the dispatch rows and the usage lines**

- [ ] **Step 6: Run the tests and see them pass, then the whole Core suite**

Run: `dotnet test tests/Deskbar.Core.Tests`. Expected: all pass.

- [ ] **Step 7: Commit**: `feat: remote link settings and control commands`

---

### Task 7: The App's link host and DPAPI store

**Files:**
- Create: `src/Deskbar.App/Remote/DpapiSecretStore.cs`, `src/Deskbar.App/Remote/RemoteLinkHost.cs`
- Modify: `src/Deskbar.App/App.xaml.cs`:
  - create the host after `controlServer` (line 2448)
  - pass it to the `RemoteControl` the pipe uses
  - dispose it in `ExitApp` right after `controlServer?.Dispose()` (line 4468)
- Test: `tests/Deskbar.Windows.Tests/Remote/DpapiSecretStoreTests.cs`

**Interfaces:**
- Consumes: `LinkServer`, `LinkClient`, `IRemoteLink`, the Task 6 settings.
- Produces:
  - `public sealed class DpapiSecretStore(string folder) : ISecretStore`. Each secret is a file `{folder}\{name}.bin` protected with `ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)`. A file that will not unprotect reads as `Maybe.None`. The folder is `{AppPaths root}\remote`.
  - `public sealed class RemoteLinkHost(WorkspaceManager manager, ISecretStore secrets, string appVersion) : IRemoteLink, IAsyncDisposable`.
    - It watches `manager.StateChanged`, `Select`s `(RemoteServer, RemoteListenAddress, RemotePort)` and applies `DistinctUntilChanged`.
    - On a change it disposes the running `LinkServer` and, when the role is on, starts a new one on the chosen address (`ListenAddresses.Default` when null).
    - When the address is not on the machine, it publishes `Problem` `"{address} is not on this machine now. Is Tailscale running?"` and tries again every 30 s.
    - The one `LinkClient` lives for the app's lifetime.
    - `Changed` merges both `Status` streams.
    - `LinkIdentity` is `(manager.MachineId(), Environment.MachineName, appVersion)`.
    - `appVersion` is `UpdateService.DisplayVersion`.

- [ ] **Step 1: Write the failing DPAPI test**

```csharp
[Fact] public void A_secret_round_trips_and_is_not_plain_on_disk()
// Save("x", [1..32]) → Load("x") equals; the file bytes do not contain the 32 bytes in order
[Fact] public void A_damaged_file_reads_as_none()   // write junk to x.bin → Load("x") is None
```

- [ ] **Step 2: Run it and watch it fail**

Run: `pwsh scripts/test-hidden.ps1` (filter to `DpapiSecretStoreTests` if the script takes one). Expected: build error.

- [ ] **Step 3: Implement `DpapiSecretStore`**, then run the test and see it pass.

- [ ] **Step 4: Implement `RemoteLinkHost` and wire it into `App.xaml.cs`**, with a comment at each wiring point naming the spec.

- [ ] **Step 5: Build Release with warnings as errors**

Run: `dotnet build -c Release -warnaserror`. Expected: 0 warnings, 0 errors.

- [ ] **Step 6: Commit**: `feat: the app runs the remote link from its settings`

---

### Task 8: Manage, on both sides, and the user docs

**Files:**
- Modify: `src/Deskbar.App/ManageWindow.xaml`. Add a new Settings-tab section after the keep-manager box (~line 202), headed `Claude sessions on another PC`.
- Create: `src/Deskbar.App/ManageWindow.Remote.cs` (partial)
- Modify: `src/Deskbar.App/ManageWindow.xaml.cs`. Call `ShowRemote()` where `ShowKeepManagerRunning` is called, and subscribe to `remote.Changed` the way `StateChanged` is (line 125), disposed on `Closed`.
- Modify: `docs/features/manage.md`

**Interfaces:**
- Consumes: `IRemoteLink`, the Task 6 setters, `LinkStatusText`, `ListenAddresses`.

The section, top to bottom, in the existing style (checkbox at margin 40, dim explanation at margin 60 and opacity 0.75, text boxes with an Apply button like `ClaudeMaxSessionsBox`):

```
Claude sessions on another PC
  This PC
    Root folder for my repos   [E:\repos              ] [Apply]
    Server   [100.88.1.2:47821 ]  Code [ABCDE-FGHJK]  [Pair]      (once paired: [Unpair])
    Connected to WINSERVER, Deskbar 2.6.190. Last heard just now.          <- LinkStatusText, client side
  [x] Run Claude sessions for another PC
      Turn this on on the always-on machine. This PC then accepts one paired PC over your private
      network. Windows may ask whether Deskbar may accept connections: allow it.
    Root folder for remote work   [D:\remote             ] [Apply]
    Listen on   [100.88.1.2 (Tailscale) v]  Port [47821] [Apply]
    [Show pairing code]   ABCDE-FGHJK  for 100.88.1.2:47821, valid until 14:20   <- shown after the click
    Listening on 100.88.1.2:47821. DESKTOP-ABC last seen 3 h ago.            [Forget paired PC]
```

- The server rows are disabled while the role is off. The client's Server and Code boxes are hidden once paired.
- The status lines refresh on `Changed` and on a 30 s timer, so "last heard" keeps moving.
- Every failure goes through the window's existing `Complain`.

- [ ] **Step 1: Add the XAML and the partial**
- [ ] **Step 2: Build Release with warnings as errors.** Expected: 0 warnings.
- [ ] **Step 3: Check it live without the user's profile.** Start the Debug build with `DESKBAR_APPDATA` set to a scratch folder (README's Development section), and do not restart the user's own Deskbar. Then:
  - Turn the role on, show a code, and pair the same instance to `127.0.0.1:<port>`. Loopback is accepted by the client even though it is not a listen candidate.
  - Both status lines read Connected.
  - `deskbar.cmd remote status` agrees, run against the scratch instance's pipe.
  - Turn the role off: the client line moves to `Connecting… Last try: No answer…`.
- [ ] **Step 4: Add a "Claude sessions on another PC" section to `docs/features/manage.md`.** Cover what each box does, that Tailscale is the recommended network, and that sessions do not run there yet (this is step 2 of the design).
- [ ] **Step 5: Commit**: `feat: Manage shows and sets up the remote link`

---

## After the last task

- One whole-branch review on the strongest model, given this plan, the spec and the Review Focus above.
- Open the PR with the task link on top and `## Release notes` saying, for users: "Manage has a new section, Claude sessions on another PC, that pairs this PC with an always-on Windows machine over your private network and shows whether the two are connected. Sessions do not run there yet."
