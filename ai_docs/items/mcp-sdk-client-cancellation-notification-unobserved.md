# mcp-sdk-client-cancellation-notification-unobserved — Trace the missing modern MCP client cancellation notification

**row:** `mcp-sdk-client-cancellation-notification-unobserved` · **pri:** `Medium` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:943–991`
- `tests/RoslynMcp.Tests/WorkspacePathMrtrWireTests.cs:1137–1152`
- `tests/RoslynMcp.Tests/Helpers/InMemoryMcpClientServerHarness.cs`

## Acceptance

- [ ] Reproduce the held modern SDK request with its exact request ID and a minimal independent SDK transport fixture. Observe outgoing and incoming `notifications/cancelled`, the real callback order, and the corresponding raw SDK server request token. Keep the original client task and server work owned until terminal.
- [ ] Determine whether the observed missing notification originates in client registration or sender scheduling, the transport, or the fixture. Verify the exact resolved SDK lineage, request capabilities and supported-era behavior before attributing a product or dependency defect.
- [ ] Recheck the MRTR ownership prerequisite and qualify the complete correction against release policy and production wire behavior. If a stable contract change is required, defer with raw evidence, ADR and migration trigger. Keep existing notification and cancellation assertions.

## Evidence

- L0 in the modern hermetic test envelope, pre-existing, P2 / I5. At exact `c0cc0250fab18aa2bb8800bf578b482c1fe20579`, four diagnostic runs with the `Directory.Packages.props:6` SDK pin and installed `ModelContextProtocol.Core` 2.3.0 saw request ID 2, client cancellation, and no incoming `notifications/cancelled` during the three-second observation window. The raw request token and matching registered-load token stayed uncanceled before transport disposal. Independent test-only release reaped the held load and request after the boundary.
- The observation does not establish why the notification was missing or a protocol-era-wide effect. Independent control on the production stdio route and exact SDK lifecycle remains required. This is distinct from test cleanup ownership.
