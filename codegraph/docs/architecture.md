# Architecture

*Author: Alan Seunarayan*

[Home](README.md) · [Installation](installation.md) · [Usage](usage.md) · [Use cases](use-cases.md) · [How it works](how-it-works.md) · [Language versions](language-versions.md) · [Performance](performance.md) · **Architecture** · [Measured results](measured-results.md) · [The story](story.md) · [What is missing](roadmap.md) · [Contributing](contributing.md)

---

## Contents

- [Components](#components)
- [Source layout](#source-layout)
- [Processes](#processes)
- [The graph file](#the-graph-file)
- [Three ways to ask](#three-ways-to-ask)
- [Language routes](#language-routes)
- [The record contract](#the-record-contract)
- [The live protocol](#the-live-protocol)
- [Concurrency](#concurrency)
- [Security and privacy](#security-and-privacy)
- [Design decisions](#design-decisions)
- [Add a language](#add-a-language)
- [Limits](#limits)

## Components

![Components: repository, codegraph-index, graph.db, codegraph-mcp, the codegraph CLI, the client and the live daemon](images/architecture.svg)

| Component | Function |
|---|---|
| `codegraph-index` | Reads the code and writes the graph. With `--watch`, it is the live daemon. |
| `codegraph-ts` | A Node.js extractor for TypeScript, JavaScript and Angular. The indexer starts it. |
| SCIP indexers | External tools: scip-java, scip-go, rust-analyzer and scip-python. The indexer starts them and imports their output. |
| `graph.db` | One DuckDB file for each worktree. It holds all languages. |
| `codegraph-mcp` | The MCP server. It keeps a copy of the graph in memory and answers 35 tools over stdio. With `CODEGRAPH_MODE=lite` or `lite-cli`, it offers no tools. |
| `codegraph` | The command-line tool. It opens the graph read-only, answers one question as JSON on stdout, and stops. In the lite-cli mode, the client calls it from the shell. `codegraph hook` writes the [question log](../MCP-SERVER.md#question-log-opt-in-claude-code). |
| C# scripts | A C# file that references `CodeGraph.Client` and calls `CodeGraphClient`. In the lite mode, the client writes one and runs it with `dotnet run`. |
| The live daemon | Keeps the code loaded. It indexes each save and answers the live tools over a local pipe. |
| Language servers | typescript-language-server, jdtls, gopls, pyright or rust-analyzer. The live daemon uses them for languages other than C#. |

## Source layout

| Folder | Content |
|---|---|
| `src/CodeGraph.Processes` | Runs a short command within a time limit that holds. No dependencies; also packed for other tools. |
| `src/CodeGraph.Workspaces` | Finds a usable .NET SDK and opens a C# solution with Roslyn, without the graph; also packed for other tools. |
| `src/CodeGraph.Core` | The model, the DuckDB store, the in-memory graph and its walks, the full-text and vector search, freshness, telemetry and the live protocol. |
| `src/CodeGraph.Indexer` | `codegraph-index`: the Roslyn extractor, the record and SCIP import, the export, the LSP bridge and the live daemon. |
| `src/CodeGraph.Contracts` | `ICodeGraph` and its records: the typed API that the MCP server, C# scripts and the `codegraph` CLI share. No dependencies. |
| `src/CodeGraph.Client` | `CodeGraphClient`, the one `ICodeGraph` implementation, over `GraphStore`. `Open()` reads the graph through a read-only `[LibraryImport]` binding to the DuckDB C library. No Roslyn; trim- and AOT-safe. |
| `src/CodeGraph.Cli` | `codegraph`: the command-line tool over the client, JSON on stdout, and the question-log hook. The project builds Native AOT; the release archives carry it ReadyToRun. |
| `src/CodeGraph.Mcp` | `codegraph-mcp`: the MCP server and its tools. find_symbol, outline, callers_of, callees_of, impact_of, tests_for and snippet take their data from `CodeGraphClient`. |
| `src/CodeGraph.Web` | The graph viewer for `codegraph-mcp --web`. |
| `extractors/typescript` | `codegraph-ts`: the TypeScript and Angular extractor, with typescript-language-server. |
| `obsidian-plugin` | The Obsidian plugin (retired; kept in the repo). Plain CommonJS with no dependencies, bundled into `main.js`. |
| `tests/CodeGraph.Tests` | The .NET test suite. |
| `bench` | The [lite benchmark](../bench/README.md): `codegraph-modebench`, its tasks, the profile of each mode and the results. |
| `tools/CodeGraph.Bench` | The benchmark tool. |
| `tools/corpus` | The generated codebases and the Docker test matrix. |
| `tools/obsidian-e2e` | The plugin tests in real Obsidian, headless in Docker, and the screenshot script (retired; kept in the repo). |

Only `src/CodeGraph.Workspaces`, `src/CodeGraph.Indexer` and `extractors/typescript` know about compilers.
The first opens a C# solution with Roslyn. The indexer drives Roslyn, the SCIP indexers and the language servers. The extractor drives the TypeScript compiler and `@angular/compiler`.
The store and the server do not depend on a language.

## Processes

| Process | Starts | Stops | Reads | Writes |
|---|---|---|---|---|
| `codegraph-index` (one run) | You, or `init` | After the index | Source files | The graph |
| `codegraph-index --watch` | You, or the server | Ctrl+C, a signal, or the idle time | Source files | The graph |
| `codegraph-mcp` | The client | When the client stops | The graph | Telemetry only |
| `codegraph` | You, a script, or the client's shell | After one answer | The graph | Nothing. `codegraph hook` writes the question log. |
| `codegraph-ts`, SCIP indexer | The indexer | After the index | Source files | Records on stdout, or an index file |
| Language server | The live daemon | With the live daemon | Source files | Nothing |

## The graph file

The graph is a DuckDB file at `<worktree root>/.codegraph/graph.db`.

| Table | Content |
|---|---|
| `nodes` | One row for each node: id, kind, name, full name, signature, file, lines, modifiers and language. |
| `edges` | One row for each edge: from id, to id, kind. |
| `edge_origins` | The file that made each edge. The incremental index uses it. |
| `files` | The path, the SHA-256 hash and the language of each indexed file. |
| `search_docs`, `search_terms` | The BM25 full-text index for `search_code`. |
| `embeddings` | The vectors for meaning-based search, when an endpoint is set. |
| `meta` | The schema version, the solution, the commit, the index time and the settings of each language. |

The schema version is 6.
When the version changes, the indexer builds the graph again from the start.

## Three ways to ask

The client can reach the graph in three ways.
`CODEGRAPH_MODE` on `codegraph-mcp` selects the way, and the client gets the instructions for that way.

| Mode | The client | What enters the context of the client |
|---|---|---|
| `direct` (the default) | Calls the MCP tools. | Each tool answer. |
| `lite-cli` | Runs `codegraph` in the shell and filters the JSON with `jq`. | Only what the shell command prints. |
| `lite` | Writes a C# script that calls `CodeGraphClient`, and runs it with `dotnet run`. | Only what the script prints. |

All three use the same API, `ICodeGraph` in `src/CodeGraph.Contracts`, and its one implementation, `CodeGraphClient`.
The MCP tools find_symbol, outline, callers_of, callees_of, impact_of, tests_for and snippet format the answers of `CodeGraphClient`.
Thus the three modes answer from the same queries, and only the way to ask is different.

The MCP server walks its copy of the graph in memory.
`codegraph` and the scripts open the file read-only through the DuckDB C library and answer with SQL.
They do not mark stale rows.

[Measured results](measured-results.md#code-mode-lite) gives what each mode cost in tokens.

## Language routes

There are three routes from code to graph:

| Route | Languages | How it gets the records |
|---|---|---|
| Roslyn | C# | In the indexer process. The indexer walks the syntax trees with the semantic model. |
| Node extractor | TypeScript, JavaScript, Angular | The indexer starts `node cli.mjs` and reads records from stdout. |
| SCIP | Java, Kotlin, Scala, Go, Rust, Python | The indexer starts the SCIP indexer, then reads the index file. |

All three routes give the same nodes and edges to the same writer.
Thus the graph tools work for all languages.
The live tools need the live daemon, and for languages other than C# a language server.
`data_flow` works for C# only.

## The record contract

An extractor writes one JSON record on each line.
`codegraph-index import` reads these records.

```json
{"type":"header","language":"typescript","tool":"codegraph-ts 0.1.0","root":"/repo/web","target":"/repo/web/angular.json"}
{"type":"node","id":"ts:src/app/user.service.ts#UserService.load","kind":"Method","name":"load","file":"src/app/user.service.ts","start":14,"end":17}
{"type":"edge","from":"ts:src/app/user.service.ts#UserService.load","to":"ts:src/app/http.service.ts#HttpService.get","kind":"Calls"}
```

| Record | Content |
|---|---|
| `header` | The language, the tool, the root and the target. It is the first record. |
| `file` | A source file. The importer records its hash. |
| `node` | A node and its fields. |
| `edge` | An edge and the file that made it. |
| `search` | The text parts for full-text search. |
| `embed` | The text for an embedding. |
| `meta` | A setting, stored as `lang.<language>.<key>`. |

`codegraph-index export` writes the same records.
[EXTRACTORS.md](../EXTRACTORS.md#the-record-contract) gives all the fields.

## The live protocol

The server and the live daemon talk over a local pipe.
On Linux and macOS, the pipe is a Unix domain socket.
On Windows, it is a named pipe.

- The pipe name comes from a hash of the graph path.
- Each request is one JSON line, and each answer is one JSON line.
- Each request uses a new connection.

Before each tool call, the server makes sure that the pipe exists.
This check does not connect, so it takes microseconds when no live daemon runs.

## Concurrency

- **Many readers, one writer.** Many server processes can read one graph. One indexer writes it.
- **Swap, not edit.** A full index writes a new file and renames it over the old file. A reader never sees a half-written graph.
- **One live daemon for each graph.** A second `--watch` on the same graph finds the first one and stops.
- **Incremental writes.** An incremental index writes in one transaction and then runs a checkpoint.
- **A copy in memory.** The server loads the graph into memory in the background. It loads it again when the
  graph file changes. Until the new copy is loaded, calls use SQL on the file. The copy holds no lock on the
  file, so it does not stop the indexer.

## Security and privacy

- All processes run on your machine.
- No source code leaves your machine.
  The only exception is an embeddings endpoint, which you must set yourself.
- The server only reads the graph. It does not change your files.
- The live tools `check_change` and `rename_preview` do their work in memory. They do not write to disk.
- The pipe is local. It does not open a network port.
- `codegraph` and `CodeGraphClient` open the graph read-only. `QueryAsync` and `codegraph query` run one SELECT with external access off, a row limit and a time limit.
- The question log is off until you add the hooks. It holds your prompts, in `.codegraph/questions.jsonl` on your machine.

## Design decisions

| Decision | Reason |
|---|---|
| Use the compiler of each language | A text search finds wrong matches and misses calls through interfaces and base classes. |
| One DuckDB file for each worktree | One `.mcp.json` file serves all worktrees. Each worktree has its own graph. |
| The graph is the system of record | Transitive questions are much faster on indexed edges than on a compiler. |
| The server walks a copy in memory | DuckDB is made for scans, not for walks from node to node. A recursive SQL walk read the edge table again at each depth. The arrays in memory are 10 to 5,000 times faster, and the SQL stays as the reference for the tests. |
| The live daemon is optional | The graph tools work without it. The live tools add positions, diagnostics and what-if compiles. |
| Short walk answers | A large answer fills the context of the client. 200 rows and the counts are enough to decide. |
| One typed API for all readers | `ICodeGraph` serves the MCP server, the CLI and C# scripts. A benchmark of the modes then compares only the way to ask. |
| The client binds the DuckDB C library itself | The reader of DuckDB.NET.Data gives trim and AOT warnings. A small `[LibraryImport]` binding lets the CLI build Native AOT. Writes still use DuckDB.NET. |
| The archives carry the CLI ReadyToRun | Native AOT for linux-arm64 on the x64 build machine needs a cross toolchain. The start-up time of the ReadyToRun CLI is not measured. |
| SCIP for breadth | One importer gives six languages. A language that needs more gets its own extractor, as TypeScript did. |
| TypeScript 6 for the extractor | TypeScript 7 is the native compiler. It has no compiler API that a Node.js program can use. |

## Add a language

1. **Select the route.**
   If a SCIP indexer exists, add an entry to `ScipIndexers.All` in `src/CodeGraph.Indexer/ScipIndexers.cs`.
   Give the language, the build file names, the tool, a function that makes its arguments, the install command,
   the file extensions and the version that you tested with (`Tested`).
2. **Or write an extractor.**
   Write a program that writes the records in [The record contract](#the-record-contract).
   Use `extractors/typescript` as an example.
3. **Add the language server.**
   Add the server command to `LspServer.For` in `src/CodeGraph.Indexer/Lsp/LspServer.cs`.
4. **Add tests.**
   Add a fixture with the edges that each feature must make.
   Add the language to the generator in `tools/corpus/gen.py`.
5. **Run the corpus.**
   Run `tools/corpus/run.py` and make sure that the summary shows no differences.

## Limits

- In a repository with more than one language, `--watch` on the C# solution updates only C#.
- The languages other than C# index the full workspace on each save.
- `data_flow` works for C# only.
- There is no native Java extractor. Java uses scip-java.
  scip-java tells calls and reads apart only by the kind of the target.
- The graph does not connect calls between languages, for example an HTTP call from TypeScript to a C# controller.

---

← Previous: [Performance](performance.md) · Next: [Measured results](measured-results.md) →
