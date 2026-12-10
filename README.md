# xquery-mcp

An MCP server for XQuery — spec reference lookup, query validation, and XQuery/XPath execution powered by the [PhoenixmlDb](https://github.com/phoenixmldb) engine.

<!-- mcp-name: io.github.phoenixmldb/xquery-mcp -->

## Install

### Option 1: Self-contained binary (no .NET required)

Download the latest release for your platform from [GitHub Releases](https://github.com/phoenixmldb/xquery-mcp/releases):

| Platform | Download |
|----------|----------|
| Linux x64 | `xquery-mcp-linux-x64` |
| Linux ARM64 | `xquery-mcp-linux-arm64` |
| macOS x64 | `xquery-mcp-osx-x64` |
| macOS ARM64 | `xquery-mcp-osx-arm64` |
| Windows x64 | `xquery-mcp-win-x64.exe` |

```bash
# Linux/macOS
chmod +x xquery-mcp-linux-x64
./xquery-mcp-linux-x64
```

### Option 2: .NET tool (requires .NET 10 SDK)

```bash
dotnet tool install -g xquery-mcp
```

## Configure

Add to your MCP client configuration:

**Claude Code** (`.mcp.json`):
```json
{
  "mcpServers": {
    "xquery": {
      "command": "xquery-mcp"
    }
  }
}
```

**Claude Desktop** (`claude_desktop_config.json`):
```json
{
  "mcpServers": {
    "xquery": {
      "command": "xquery-mcp",
      "args": []
    }
  }
}
```

## Transports and options

The server speaks MCP over **stdio** by default. `--http` serves **Streamable HTTP** instead:

```bash
xquery-mcp --http                                  # http://127.0.0.1:3001 (xslt-mcp uses 3002, so both can run)
xquery-mcp --http --urls http://127.0.0.1:8080
```

One URL serves both protocol generations. A client on the `2026-07-28` protocol is served
statelessly (no `Mcp-Session-Id`); a client that starts with `initialize` gets a session, on the
same URL.

The HTTP server binds to loopback unless `--urls` names another address. It has no
authentication, so it prints a warning when it is reachable from other hosts. Against DNS
rebinding:

- A request whose `Host` header is not a loopback name, a host named in `--urls`, or an
  `--allowed-host` gets HTTP 400.
- A request with no `Origin` header (a client that is not a browser) is accepted. A request with
  an `Origin` must match the server exactly: the same scheme, an allowed host, and the port the
  server listens on. Anything else, including a page served from another local port, gets
  HTTP 403.

| Option | Effect |
|--------|--------|
| `--http` | Serve Streamable HTTP instead of stdio. |
| `--urls <url>[;<url>...]` | Where to listen (with `--http` only). Default `http://127.0.0.1:3001`. |
| `--allowed-host <name>` | Also accept this host name in the `Host` and `Origin` headers (with `--http`). Repeatable. Use it when clients reach the server by a name that `--urls` does not give, for example behind a wildcard bind. |
| `--allow-root <dir>` | Let the run tools read files and import modules from under `<dir>`. Repeatable. |
| `--allow-network` | Let the run tools read and import over `http:` and `https:`. |
| `--timeout <seconds>` | Stop a compile or a query that runs longer than this. Default 30; at most 2147483 (about 24.8 days). |
| `--corpus <dir>` | Load the spec corpus from `<dir>` instead of the embedded copy. `--spec-path` and the `XQUERY_SPEC_PATH` variable do the same. |

An option the server does not know is ignored, with one warning line on stderr
(`unknown option X ignored`). A bad value for a known option (for example `--timeout x`) stops
the server with exit code 2.

### File and network access

The run tools (`xquery_evaluate`, `xquery_run`, `xquery_test`, `xpath_evaluate`, and
`xquery_compile` / `xquery_validate` for module imports) **refuse every file and network read by
default**: `fn:doc`, `fn:doc-available`, `fn:unparsed-text` and its variants, `fn:collection`,
`fn:json-doc`, module imports by location, and schema location hints. Input given inline with
`inputXml` always works.

A refused read normally comes back with the engine's own error code (`FODC0002` for `fn:doc`,
`FOUT1170` for `fn:unparsed-text`, `XQST0059` for a module import), and the message tells how to
allow it. A refusal that has no engine code is error `XMCP0007`.

`--allow-root <dir>` admits reads under that folder only; the engine compares canonical paths, so
a symbolic link that points out of the folder is refused. `--allow-network` admits `http:` and
`https:`. No option admits writes. With either option on, `tools/list` reports the run tools as
`openWorldHint: true`.

A compile or a query that runs past `--timeout` is stopped with error `XMCP0004`; for
`xquery_evaluate` and `xpath_evaluate` the limit covers the compile and the run together.
Cancellation from the client stops them too. The engine does not stop a module download that
is in progress, so a timed-out compile can continue in the background until the download ends;
at most one compile per processor runs at a time, so such compiles cannot accumulate. A call
waits for a free compile slot within its own `--timeout`, with at most four waiting calls per
slot. A call that cannot get a slot (the wait ends, or the queue is full) is error `XMCP0008`
(`server busy: all compile slots are in use; try again`); it did not start, so it is not a
timeout.

A serialization parameter document (`declare option output:parameter-document`) is a read like
any other: the engine reads it under the same policy.

A query error keeps its own code. For `fn:error` the code is the error QName: the bare name
for a standard error (`FOER0000`, `XPTY0004`), else `Q{uri}local` (for example `Q{urn:x}e`), and
the message is the description.

An unexpected failure inside the server is error `XMCP0009`. It comes back as a result
(`isError: true` where the tool returns a tool result, `ok: false` in the tools that return
JSON text). Only a client's cancellation leaves a tool as a cancellation.

Input that the server cannot use is a tool error (`isError: true`): `inputXml` that is not
well-formed XML is error `XML` (with its line and column), and `variables` that is not a JSON
object is error `XMCP0002`.

### XQuery version checks

The run, validate, lookup, search and list tools take an optional `version`: `"1.0"`, `"3.0"`,
`"3.1"` or `"4.0"`. A query's declared version is that argument; without it, the prolog's
`xquery version "x"`; without that, none, and no check is made.

- `xquery_validate` **rejects** a query that uses a feature newer than its declared version. Each
  feature is an error `XMCP0005` that names it and the version that added it, for example
  `map constructor is not in XQuery 3.0 (added in 3.1)`.
- The run tools still run such a query (the engine implements XQuery 4.0) and list the same
  messages in `warnings`.
- Lookups give the version that added each entry (`since:`). A lookup of an entry newer than the
  requested version says `not in XQuery <version> (added in <since>)`. Search and list tools leave
  such entries out.

`xpath_evaluate` uses the XPath numbering: `"2.0"` (XPath 2.0, the level of XQuery 1.0),
`"3.0"`, `"3.1"`, or `"4.0"` (XPath 4.0 draft). It refuses `"1.0"` with `XMCP0006`: XPath 1.0
cannot be checked, because its type system and function library differ from XPath 2.0, not only
its syntax. Its messages use the XPath numbering, for example
`string concatenation operator (||) is not in XPath 2.0 (added in XPath 3.0)`.

XQuery Update Facility entries carry the Update Facility version (`since: XQuery Update
Facility 1.0`). The XQuery version does not filter them, and the check does not reject update
expressions because of the XQuery version.

The check reads the engine's own parse tree. It knows the syntax each version added (for
example `group by`, `switch`, `try`/`catch`, `||` and `!` in 3.0; maps, arrays, `?` lookups,
`=>` and string constructors in 3.1; records, `while` and keyword arguments in 4.0) and checks
function calls against the corpus. A function that the corpus does not hold is not checked.

### Name lookups

Lookups try the exact name first (`fn:string` is `fn:string`, not `fn:string-join`). Only when
no entry has that name do they fall back to the closest name that contains it, and then the
result says it is a fuzzy match.

### Compile handles

`xquery_compile` returns a handle that is a hash of the query text. The compiled query is kept
in the server process, for every client and session. A handle that the process does not hold
(after a restart, on another instance, or after eviction from the cache) is a tool error:
`unknown or expired handle; call xquery_compile again`.

### Caching

`tools/list`, `prompts/list`, `resources/list`, `resources/templates/list` and `resources/read`
results carry `ttlMs` (one hour) and `cacheScope: "public"`: the corpus and the tool set do not
change while the server runs. `tools/list` is sorted by name.

## Tools

### Spec Reference
| Tool | Description |
|------|-------------|
| `xquery_lookup_expression` | Look up XQuery expressions — FLWOR, path, typeswitch, etc. |
| `xquery_lookup_function` | Look up XPath/XQuery functions — signature, parameters, examples |
| `xquery_lookup_prolog` | Look up prolog declarations — namespaces, functions, modules |
| `xquery_lookup_error_code` | Look up error codes with descriptions and fix suggestions |
| `xquery_search` | Full-text search across all spec entries |
| `xquery_list_expressions` | List all expression types |
| `xquery_list_functions` | List all functions by category |

### Execution
| Tool | Description |
|------|-------------|
| `xquery_evaluate` | Execute an XQuery expression — returns structured JSON with errors, value, and timing |
| `xquery_validate` | Compile a query without executing — check for errors |
| `xquery_compile` | Compile a query to a reusable SHA256 handle |
| `xquery_run` | Execute a compiled handle against input with optional external variable bindings |
| `xquery_test` | Assert a query result equals an expected value (red/green TDD) |
| `xpath_evaluate` | Evaluate an XPath expression against XML |
| `xquery_explain_error` | Explain an error code with causes and fixes |

### Spec-Aware Analysis
| Tool | Description |
|------|-------------|
| `xquery_compare_versions` | Report which spec version introduced a function or expression |
| `xquery_find_examples` | Find curated, working XQuery examples by topic |
| `xquery_suggest_fix` | Given an error code, return a spec-grounded fix suggestion |
| `server_capabilities` | Report engine version, spec coverage, and supported features |

### Utilities
| Tool | Description |
|------|-------------|
| `xml_validate_schema` | Validate XML against an XSD schema given inline (it does not fetch included or imported schemas, or DTDs) |
| `xml_format` | Pretty-print XML |

## How It Works

The MCP server is built from two things: **spec reference files** and the **PhoenixmlDb XQuery engine**.

### Spec Files

The `spec/` directory contains Markdown files with YAML frontmatter covering XQuery 3.1, XPath 3.1, Functions & Operators, and the Update Facility. Each file documents one expression type, function, prolog declaration, error code, or concept:

```
spec/
  expressions/      # 20 files — FLWOR, path, typeswitch, quantified, ...
  functions/         # 70+ files organized by category
    array/           # array:size, array:get, array:join, ...
    boolean/         # fn:boolean, fn:true, fn:false, fn:not
    json/            # fn:json-doc, fn:parse-json, fn:json-to-xml, ...
    map/             # map:merge, map:get, map:keys, ...
    numeric/         # fn:count, fn:sum, fn:avg, fn:round, ...
    sequence/        # fn:head, fn:tail, fn:filter, fn:sort, ...
    string/          # fn:tokenize, fn:replace, fn:matches, ...
  prolog/            # 10 files — namespace, function, variable declarations
  update-facility/   # 6 files — insert, delete, replace, rename, transform
  error-codes/       # 23 files — XPST0003, XPTY0004, FORG0001, ...
  concepts/          # 6 files — atomization, focus, serialization, ...
```

Every file has this structure:

```markdown
---
name: FLWOR
category: expression
since: "1.0"
spec_url: https://www.w3.org/TR/xquery-31/#id-flwor-expressions
---

# FLWOR Expressions

The primary iteration and binding mechanism in XQuery.

## Syntax
...
```

At startup, the server loads all Markdown files, parses the YAML frontmatter, and builds an in-memory index. The lookup tools search this index by name, category, or full-text keywords. The content is returned directly to the AI agent as Markdown.

### Execution Engine

The execution tools (`xquery_evaluate`, `xquery_validate`, `xpath_evaluate`) delegate to the [PhoenixmlDb.XQuery](https://www.nuget.org/packages/PhoenixmlDb.XQuery) engine — a .NET implementation of XQuery 3.1 and 4.0 with Full-Text Search and Update Facility. This means the MCP server can not only look up how a feature *should* work, but also run it and show you the actual output.

### Embedded Resources

The spec files are embedded in the server as assembly resources, and the server always uses
that copy unless `--corpus <dir>` (or `--spec-path`, or `XQUERY_SPEC_PATH`) names a folder:

```bash
xquery-mcp --corpus /path/to/spec
```

## Spec Coverage and Contributing

The spec reference files were AI-generated from the W3C XQuery 3.1, XPath 3.1, and Functions & Operators specifications. They are interpretive summaries derived from the published standards — useful as reference for AI agents, but not a verbatim reproduction of the spec text. Every entry includes a `spec_url` linking to the authoritative W3C source.

**We're actively filling gaps and improving accuracy.** The initial release was generated from an LLM's training data without systematically checking against the spec's table of contents, which means coverage skewed toward frequently-discussed features and missed advanced/niche areas.

### Areas where we'd welcome help

- **Full-Text Search** — The XQuery Full-Text extension (`ft:contains`, `fts:` functions, match options) is lightly covered.
- **Update Facility** — Transform expressions, pending update lists, and compatibility rules need deeper coverage.
- **Window clauses** — Tumbling and sliding window syntax in FLWOR expressions.
- **Group by / order by** — Detailed behavior for edge cases (empty sequences, collations, stable ordering).
- **Error code completeness** — The XQuery/XPath specs define 100+ error codes. We have 23.
- **Serialization** — The full serialization parameter matrix for XQuery output.
- **Schema-aware types** — Schema imports, type annotations, and validate expressions.

### How to contribute

1. Fork this repo
2. Add or edit files in `spec/` — follow the existing YAML frontmatter + Markdown format
3. Submit a PR

The only requirements are: the `name`, `category`, and `since` frontmatter fields must be present (`since` is the XQuery version that added the entry; an entry from another specification adds `spec:`, for example `spec: xquf` with the Update Facility version in `since`), and the content should be accurate to the W3C spec. If you're unsure about a detail, include a note and link to the relevant spec section — an incomplete-but-honest entry is better than a confident-but-wrong one.

## License

Apache-2.0
