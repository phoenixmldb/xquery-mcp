# xquery-mcp release notes

## 3.3.2

Runs on the PhoenixmlDb.XQuery 3.3.0 engine.

- Listed in the MCP Registry as `io.github.phoenixmldb/xquery-mcp`; NuGet MCP server package type.
  The package carries the registry entry at `.mcp/server.json`, so NuGet.org shows it as an MCP
  server, with a client configuration that starts it with `dnx xquery-mcp`.

## 3.3.1

Runs on the PhoenixmlDb.XQuery 3.3.0 engine.

### Transports
- `--http` serves Streamable HTTP on `http://127.0.0.1:3001` (change it with `--urls`). Clients on the `2026-07-28` protocol are served without a session; clients that start with `initialize` get a session on the same URL. stdio stays the default.
- Over HTTP, a request with a foreign `Host` header gets 400. A request with an `Origin` header must match the server exactly (scheme, host and port); otherwise it gets 403. `--allowed-host <name>` adds a host name. A non-loopback `--urls` prints a warning, because the server has no authentication.
- An unknown command-line option is ignored with one warning line on stderr. A bad value for a known option stops the server with exit code 2.

### File and network access
- The run tools read no files and no network resources unless the server starts with `--allow-root <dir>` (repeatable; files under that folder only) or `--allow-network` (http and https). This covers `fn:doc`, `fn:doc-available`, `fn:unparsed-text`, `fn:collection`, `fn:json-doc`, module imports by location and schema location hints. Input given inline with `inputXml` still works.
- A refused read keeps the engine's error code (for example `FODC0002`), and its message tells how to allow the read. A refusal without an engine code is `XMCP0007`.
- A compile or a query that runs longer than `--timeout <seconds>` (default 30, at most 2147483) stops with `XMCP0004`. A cancelled request stops it too.
- When every compile slot is in use and a call cannot get one, it gets `XMCP0008` ("server busy: all compile slots are in use; try again") at once or at its timeout.
- A serialization parameter document is read under the same access rules as any other file.
- An unexpected failure inside the server is a result with code `XMCP0009`, not a generic message.
- `fn:error` with a code in a namespace of its own reports the code as `Q{uri}local`; standard codes stay bare (`FOER0000`).
- `inputXml` that is not well-formed XML is a tool error with code `XML`; `variables` that is not a JSON object is a tool error with code `XMCP0002`.
- `xml_validate_schema` does not fetch included or imported schemas, or DTDs. Give the whole schema inline.

### XQuery versions
- The run, validate, lookup, search and list tools take an optional `version` (`1.0`, `3.0`, `3.1`, `4.0`). Without it, the query's `xquery version` declaration applies.
- `xquery_validate` rejects a feature newer than the declared version with `XMCP0005`, for example `map constructor is not in XQuery 3.0 (added in 3.1)`. An unknown version is `XMCP0006`.
- The run tools still run such a query and list the same messages in a new `warnings` field.
- `xpath_evaluate` takes the XPath numbering: `2.0`, `3.0`, `3.1` or `4.0`. It refuses `1.0` with `XMCP0006`.
- Lookups show the version that added each entry. A lookup of a newer entry says `not in XQuery <v> (added in <since>)`; search and list tools leave such entries out.
- The `since` values in the spec corpus are corrected: functions, expressions, prolog declarations, concepts and error codes that XQuery 1.0 or Functions and Operators 1.0 define now say 1.0, and the 3.0 additions say 3.0.
- XQuery Update Facility entries show the Update Facility version (`XQuery Update Facility 1.0`). The XQuery version does not filter them, and update expressions are not rejected because of the XQuery version.

### Lookups and handles
- Lookups try the exact name first. A fallback to the closest name is marked as a fuzzy match.
- A compile handle that the server does not hold (after a restart, on another instance, or after it leaves the cache) is a tool error: `unknown or expired handle; call xquery_compile again`. Handles do not depend on a session.

### Protocol details
- `tools/list`, `prompts/list`, `resources/list`, `resources/templates/list` and `resources/read` results carry `ttlMs` (one hour) and `cacheScope: "public"`. `tools/list` is sorted by name.
- Every tool has a title and read-only, destructive, idempotent and open-world hints. With `--allow-root` or `--allow-network`, the run tools report `openWorldHint: true`.

### Spec corpus
- The server uses its embedded corpus unless `--corpus <dir>` (or `--spec-path`, or `XQUERY_SPEC_PATH`) names a folder.

## 1.4.0 — 2026-05-23

Major release combining four shippable phases of work. Consumers upgrading from 1.0.1 will see all of these features at once.

### Structured execution returns (was Phase A)
- All execution tools now return JSON `QueryResult` envelopes instead of plain strings.
- Shape: `{ ok, value?, count?, elapsedMs?, errors? }` with errors carrying `{ code, message, line, column, sourceSnippet }`.
- Empty XQuery sequences signal as `count: 0` with no `value` key — agents can disambiguate empty sequence from empty string.
- Runtime exception handling narrowed to `XQueryRuntimeException` and `XQueryException` — no more silently swallowed OOM/cancellation.
- Affected tools: `xquery_evaluate`, `xquery_validate`, `xpath_evaluate`.

### Compile handles + external variables (was Phase B)
- New `xquery_compile` returns a SHA256-keyed handle for a compiled query.
- New `xquery_run` applies a handle to input + optional external variables, skipping re-compilation.
- `xquery_evaluate` and `xquery_run` accept a JSON `variables` arg to bind XQuery external variable declarations: strings as `xs:string`, numbers as `xs:double`, booleans as `xs:boolean`.
- Error codes: `XMCP0001` for unknown handle, `XMCP0002` for invalid variables JSON.

### Spec-aware tooling (was Phase C)
- `xquery_compare_versions` — for any function or expression, returns when the spec introduced it. Hyphenated function names without prefix fall back to `fn:` namespace correctly (e.g., `parse-json` resolves to `fn:parse-json`).
- `xquery_find_examples` — returns curated working examples by topic. Ships with 8 hand-authored examples: FLWOR, try-catch, window-clause, map-constructor, array-flatten, update-facility, fn:transform, module-import.
- `xquery_suggest_fix` — given an error code, returns a spec-grounded actionable suggestion. Top-10 rules cover XPST0003, XPST0008, XPST0017, XPTY0004, FORG0001, FORG0006, FOAR0001, FORX0002, FOJS0001, FODC0002.
- `xquery_test` — assertion runner. Apply a query to input and compare the result to an expected value; returns pass/fail with a diff. Wraps the actual result in a synthetic root so DeepEquals works on sequence-typed results.

### MCP discoverability (was Phase D)
- `server_capabilities` — reports engine type and version, spec coverage stats, feature flags, and the complete tool list. Call once at session start to know what you can rely on.
- 4 MCP prompts: `xquery-write-flwor`, `xquery-migrate-1-to-3`, `xquery-debug-query`, `xquery-write-test` — surfaced as slash commands in MCP clients.
- MCP resources: browse the spec corpus via `xquery://index` and `xquery://entries/{name}` URIs without explicit tool calls.

### Notes / known limitations
- `xquery_compile`'s handle cache is process-lifetime with no eviction. Acceptable for the single-user MCP server model.
- `QueryResult.Type` field was removed in late-cycle review — schema now matches what tools actually populate.

## 1.0.1 — earlier

Bumps PhoenixmlDb.XQuery 1.1.0.5 → 1.3.15. Picks up 20+ versions of engine fixes including the JSON serializer conformance work (QT3 method-json 64/74 → 73/74), full source-location coverage, Phase 2.5 perf (2.6× win), Martin Honnen bug fixes, and library-module decimal-format scoping. No MCP API changes.
