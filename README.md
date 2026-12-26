<div align="center">

**🌐 Choose Language / Selecione o Idioma / Elija el Idioma**

[![🇺🇸 English](https://img.shields.io/badge/🇺🇸%20English-Current-005CA5?style=for-the-badge)](README.md)&nbsp;&nbsp;&nbsp;[![🇧🇷 Português](https://img.shields.io/badge/🇧🇷%20Português-README__PT.md-009C3B?style=for-the-badge)](README_PT.md)&nbsp;&nbsp;&nbsp;[![🇪🇸 Español](https://img.shields.io/badge/🇪🇸%20Español-README__ES.md-C60B1E?style=for-the-badge)](README_ES.md)

</div>

---

<div align="center">

```
███████╗████████╗██████╗  █████╗ ████████╗ █████╗        ███████╗ ██████╗ ██╗
██╔════╝╚══██╔══╝██╔══██╗██╔══██╗╚══██╔══╝██╔══██╗       ██╔════╝██╔═══██╗██║
███████╗   ██║   ██████╔╝███████║   ██║   ███████║█████╗ ███████╗██║   ██║██║
╚════██║   ██║   ██╔══██╗██╔══██║   ██║   ██╔══██║╚════╝ ╚════██║██║▄▄ ██║██║
███████║   ██║   ██║  ██║██║  ██║   ██║   ██║  ██║       ███████║╚██████╔╝███████╗
╚══════╝   ╚═╝   ╚═╝  ╚═╝╚═╝  ╚═╝   ╚═╝   ╚═╝  ╚═╝       ╚══════╝ ╚══▀▀═╝ ╚══════╝
              Embedded Relational Database Engine with On-Disk B+ Trees, WAL & SQL Planner
```

---

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet)
![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=for-the-badge&logo=csharp)
![xUnit](https://img.shields.io/badge/xUnit-2.9.3-FF6D00?style=for-the-badge)
![Python](https://img.shields.io/badge/Python-3.14-3776AB?style=for-the-badge&logo=python)
![PowerShell](https://img.shields.io/badge/PowerShell-5.1-012456?style=for-the-badge&logo=powershell)
![Platform](https://img.shields.io/badge/Windows-Native-0078D6?style=for-the-badge&logo=windows)

<br/>

> **A self-contained embedded relational database written in C# 14 / .NET 10 with zero runtime dependencies.**
> Features 4 KB slotted pages, B+ Tree indexes, WAL crash recovery, MVCC/2PL locking, SQL parser, cost-based plan inspector, and a PT-BR interactive console.

<br/>

![Own Files](https://img.shields.io/badge/Own%20Files-66-blue?style=flat-square)
![Effective SLOC](https://img.shields.io/badge/Effective%20SLOC-8%2C600%2B-green?style=flat-square)
![Unit & E2E Tests](https://img.shields.io/badge/Tests-62%2F62%20Passing-brightgreen?style=flat-square)
![Warnings](https://img.shields.io/badge/Compiler%20Warnings-0-success?style=flat-square)
![Duplicates](https://img.shields.io/badge/Duplicates-0-brightgreen?style=flat-square)

</div>

---

## 📑 Table of Contents

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

<table>
<tr>
<td valign="top" width="50%">

**🏗️ System**
- [🌟 Overview](#-overview)
- [🏗️ System Architecture](#️-system-architecture)
- [🛠️ Technology Stack](#️-technology-stack)
- [🎨 Design Patterns Applied](#-design-patterns-applied)
- [📁 Project Structure](#-project-structure)

**📦 Modules**
- [📦 System Modules](#-system-modules)

</td>
<td valign="top" width="50%">

**💼 Business**
- [💼 Business Rules](#-business-rules)
- [✅ Functional Requirements](#-functional-requirements)
- [⚡ Non-Functional Requirements](#-non-functional-requirements)

**📐 Design & Ops**
- [🗄️ Data Model](#️-data-model)
- [🔄 System Flows](#-system-flows)
- [🔐 Security](#-security)
- [🚀 Installation & Execution](#-installation--execution)
- [🧪 Automated Tests](#-automated-tests)
- [📊 Metrics & Monitoring](#-metrics--monitoring)
- [⚠️ Known Limitations](#️-known-limitations)

</td>
</tr>
</table>

---

</details>

## 🌟 Overview

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

`strata-sql` is an embedded relational database management system designed to store structured tables durably in single-file page stores (`.strata`), protected by a binary Write-Ahead Log (`.wal`) and indexed via disk-backed B+ Tree files (`.idx`). Because `rustc` and `cargo` are not installed on the target Windows host, the architecture was cleanly adapted to **.NET 10 (C# 14)** with `TreatWarningsAsErrors=true` and `Nullable=enable`, keeping zero third-party runtime dependencies in production assemblies.

Users can drive the engine either through direct C# embedding (`StrataDatabase`, `SqlExecutor`, `TransactionManager`) or through the Portuguese-language CLI and interactive REPL (`strata-sql`), inspecting execution plans with `EXPLAIN`, comparing indexed lookups against sequential scans across 10,000 rows, verifying crash recovery before and after `COMMIT`, and running consistent SHA-256 backups.

### 🎯 System Objectives

| Objective | Description |
|---|---|
| 🧱 **Paged Disk Storage** | Persist schemas and variable-length rows inside fixed 4,096-byte slotted pages with FNV-1a header checksums (`PageManager`, `SlottedPage`). |
| 📓 **ACID Crash Recovery** | Guarantee durability and atomicity through `WriteAheadLog`, `CheckpointManager`, `SavepointCoordinator`, and Redo/Undo replay. |
| 🌲 **Fast Index Lookups** | Maintain persistent order-32 B+ Tree indexes (`BPlusTreeIndex`) alongside `SecondaryStringIndex` and `CompositeKeyEncoder`. |
| 🔍 **Relational SQL Engine** | Lex, parse, optimize, and execute `CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE`, `JOIN`, `GROUP BY`, subqueries, and `EXPLAIN`. |
| 📊 **Cost-Based Optimization** | Collect equi-width histograms (`StatisticsCollector`), fold constants (`LogicalOptimizerPasses`), and compare physical plans (`QueryPlanDiffTool`). |
| 🔒 **Concurrency Controls** | Provide two-phase locking with wait-for deadlock detection (`LockManager`) and snapshot visibility (`MvccVersionChain`). |
| 💾 **Consistent Backups** | Snapshot database and WAL files atomically with SHA-256 verification manifests (`ConsistentBackupManager`). |
| 💬 **Portuguese CLI & REPL** | Deliver interactive SQL console commands, contextual error hints, shortcuts, and standardized exit codes. |

---

</details>

## 🏗️ System Architecture

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Module Diagram

```mermaid
flowchart TB
    subgraph CLI["Console & CLI Layer (Strata.Cli)"]
        P["Program.cs\nCLI Dispatcher"]
        REPL["SqlConsoleRepl\nInteractive PT-BR Shell"]
        SH["ReplShortcutHandler\nShortcuts & Exports"]
    end

    subgraph SQL["SQL & Optimizer Layer (Strata.Core)"]
        LEX["SqlLexer & SqlParser\nTokenizer & Recursive AST"]
        OPT["QueryPlanner\nStatisticsCollector & PlanDiff"]
        EXE["SqlExecutor & Volcano\nExternalMergeSort & HashAgg"]
    end

    subgraph TX["Concurrency & Durability (Strata.Core)"]
        TM["TransactionManager\nSavepoints & Redo/Undo"]
        WAL["WriteAheadLog\nCheckpointManager & Compactor"]
        CC["LockManager (2PL)\nMvccVersionChain"]
    end

    subgraph STOR["Storage & Indexes (Strata.Core)"]
        BP["BufferPoolManager\nClockReplacer & Telemetry"]
        PM["PageManager & SlottedPage\nFSM, Overflow & Compactor"]
        BT["BPlusTreeIndex\nSecondaryIndex & Integrity"]
    end

    P --> REPL
    REPL --> SH
    P --> EXE
    REPL --> EXE
    LEX --> OPT
    OPT --> EXE
    EXE --> TM
    EXE --> BT
    EXE --> BP
    TM --> WAL
    TM --> CC
    BP --> PM
    BT --> PM

    style CLI fill:#1e3a5f,color:#fff
    style SQL fill:#1a3a1a,color:#fff
    style TX fill:#3a2a1a,color:#fff
    style STOR fill:#2a1a3a,color:#fff
```

### Architecture Layers

```mermaid
flowchart LR
    L1["CLI & PT-BR REPL\nStrata.Cli"] --> L2["SQL Parser & Cost Planner\nStrata.Core.Sql / Optimizer"]
    L2 --> L3["Volcano Execution & Constraints\nStrata.Core.Execution / Constraints"]
    L3 --> L4["WAL, 2PL Locks, MVCC & Buffer\nStrata.Core.Wal / Transactions / Buffer"]
    L4 --> L5["4 KB Slotted Pages & B+ Trees\nStrata.Core.Storage / Index"]

    style L1 fill:#1565C0,color:#fff
    style L2 fill:#2E7D32,color:#fff
    style L3 fill:#6A1B9A,color:#fff
    style L4 fill:#BF360C,color:#fff
    style L5 fill:#1e3a5f,color:#fff
```

---

</details>

## 🛠️ Technology Stack

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

<table>
<thead>
<tr>
<th>Layer</th>
<th>Technology</th>
<th>Version</th>
<th>Purpose</th>
</tr>
</thead>
<tbody>
<tr>
<td rowspan="2">Core Runtime</td>
<td>.NET SDK</td>
<td>10.0</td>
<td>Managed runtime, Span/BinaryPrimitives I/O, ahead-of-time/JIT execution</td>
</tr>
<tr>
<td>C# Language</td>
<td>14.0</td>
<td>Primary implementation language with <code>Nullable=enable</code> and <code>TreatWarningsAsErrors=true</code></td>
</tr>
<tr>
<td rowspan="2">Testing</td>
<td>xUnit</td>
<td>2.9.3</td>
<td>Unit, integration, crash-recovery, and 10,000-row E2E test suites</td>
</tr>
<tr>
<td>Microsoft.NET.Test.Sdk</td>
<td>18.8.1</td>
<td>Test runner host with <code>xunit.runner.visualstudio</code> 3.1.4</td>
</tr>
<tr>
<td rowspan="2">Tooling & Audit</td>
<td>Python</td>
<td>3.14</td>
<td>Lexical SLOC & deduplication auditor (<code>scripts/auditar_codigo.py</code>)</td>
</tr>
<tr>
<td>Windows PowerShell</td>
<td>5.1</td>
<td>Reproducible build, E2E CLI check, and demo automation (<code>scripts/demonstrar_strata.ps1</code>)</td>
</tr>
</tbody>
</table>

---

</details>

## 🎨 Design Patterns Applied

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

| Pattern | Where | Rationale |
|---|---|---|
| **Volcano Iterator** | `src/Strata.Core/Execution/VolcanoOperators.cs` | Streams tuples via `Open`/`TryNext`/`Close` across scan, filter, and limit nodes |
| **Write-Ahead Logging** | `src/Strata.Core/Wal/WriteAheadLog.cs` | Persists FNV-1a checksummed log frames before mutating data pages |
| **Two-Phase Locking + WFG** | `src/Strata.Core/Transactions/LockManager.cs` | Acquires `Shared`/`Exclusive` row & table locks and detects cycles via DFS |
| **MVCC Snapshot Chain** | `src/Strata.Core/Transactions/MvccVersionChain.cs` | Tracks `Xmin`/`Xmax` visibility without blocking concurrent readers |
| **Second-Chance / Clock** | `src/Strata.Core/Buffer/ClockReplacer.cs` | Evicts unpinned buffer frames in O(1) amortized time |
| **Cost-Based Planner** | `src/Strata.Core/Optimizer/QueryPlanner.cs` | Chooses `IndexSeekPlan` vs `SeqScanPlan` using `TableStatistics` |
| **Slotted Page Storage** | `src/Strata.Core/Storage/SlottedPage.cs` | Packs variable-length JSON-encoded rows from the page end while growing slot slots forward |
| **Atomic Replace via Temp** | `src/Strata.Core/Storage/ConsistentBackupManager.cs` | Writes temp files and SHA-256 manifests before atomic rename so originals survive crashes |

---

</details>

## 📁 Project Structure

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

```text
strata-sql/                                    # Root workspace directory
├── 📂 src/
│   ├── 📂 Strata.Core/                        # Core embedded relational engine library
│   │   ├── 📂 Buffer/                         # BufferPoolManager, ClockReplacer, BufferPoolTelemetry
│   │   ├── 📂 Catalog/                        # SchemaCatalog, TableSchema, ColumnDefinition
│   │   ├── 📂 Constraints/                    # ConstraintValidator (PK, UNIQUE, NOT NULL, CHECK)
│   │   ├── 📂 Engine/                         # StrataDatabase & DbValue runtime value model
│   │   ├── 📂 Execution/                      # VolcanoOperators, ExternalMergeSorter, SortMergeJoinOperator, HashAggregateOperator
│   │   ├── 📂 Index/                          # BPlusTreeIndex, BPlusTreeIntegrityVerifier, RangeScanCursor, SecondaryStringIndex, CompositeKeyEncoder
│   │   ├── 📂 Optimizer/                      # QueryPlanner, StatisticsCollector, LogicalOptimizerPasses, JoinOrderCostEstimator, QueryPlanDiffTool
│   │   ├── 📂 Sql/                            # SqlLexer, SqlAst, SqlParser, SqlExecutor, SqlResultFormatter, SqlBatchScriptRunner, SqlDiagnosticSuggester
│   │   ├── 📂 Storage/                        # PageManager, SlottedPage, FreeSpaceMap, SlottedPageCompactor, OverflowPageChain, PageHexInspector, ConsistentBackupManager, DatabaseIntegrityChecker, PageCacheWarmer
│   │   ├── 📂 Transactions/                   # TransactionManager, LockManager, MvccVersionChain, SavepointCoordinator
│   │   └── 📂 Wal/                            # WriteAheadLog, CheckpointManager, WalInspector, WalCompactor
│   └── 📂 Strata.Cli/                         # PT-BR CLI entry point & SQL interactive console
│       ├── 📄 Program.cs                      # CLI subcommands (demo-lote1, demo-aceite, executar-sql, backup, restaurar, inspecionar)
│       ├── 📄 SqlConsoleRepl.cs               # Interactive REPL shell with contextual help
│       └── 📄 ReplShortcutHandler.cs          # Dot-command shortcuts (.atalhos, .estatisticas, .exportar-csv)
├── 📂 tests/
│   └── 📂 Strata.Core.Tests/                  # 17 xUnit test suites (Batches 1–8) covering unit, integration & E2E scenarios
├── 📂 scripts/
│   ├── 📄 auditar_codigo.py                   # Lexical SLOC, hash-duplicate & CSV inventory auditor
│   └── 📄 demonstrar_strata.ps1               # Reproducible build, test, CLI E2E & audit script
├── 📄 StrataSql.sln                           # Visual Studio / .NET 10 solution file
├── 📄 PLANO.md                                # Architecture plan & requirement matrix
├── 📄 PROGRESSO.md                            # Batch-by-batch progress log
├── 📄 ARQUITETURA.md                          # Layer breakdown
├── 📄 MODULOS.md                              # Module directory index
├── 📄 DECISOES_TECNICAS.md                    # Architectural decision log
├── 📄 PENDENCIAS.md                           # Remaining scale backlog
├── 📄 INVENTARIO_ARQUIVOS.csv                 # Generated per-file SLOC & hash audit CSV
├── 📄 README.md                               # Primary English documentation
├── 📄 README_PT.md                            # Brazilian Portuguese documentation
└── 📄 README_ES.md                            # Spanish documentation
```

---

</details>

## 📦 System Modules

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Storage & Page Layer (`Strata.Core.Storage`)
Manages 4,096-byte disk pages (`STRT` magic, v1 header, FNV-1a checksum), variable-length slot directories, in-page compaction preserving slot IDs, multi-page overflow payloads, free-space bitmaps, and full-file integrity checks.

| Component | Key APIs | Responsibility |
|---|---|---|
| `PageManager` | `OpenOrCreate`, `AllocatePage`, `ReadPage`, `WritePage` | Fixed 4 KB paged disk I/O with corruption & version checks (`ST0001`–`ST0010`) |
| `SlottedPage` | `TryInsert`, `TryGetRecord`, `DeleteRecord`, `EnumerateLiveRecords` | Variable-length tuple storage per 4 KB page |
| `FreeSpaceMap` | `UpdatePage`, `FindPageWithFreeSpace`, `FindCompactionCandidates` | Tracks page occupancy buckets (`Full`..`Empty`) |
| `OverflowPageChain` | `WriteLargePayload`, `ReadLargePayload`, `CountChainPages` | Chains multiple overflow pages for payloads > 4,084 bytes |
| `ConsistentBackupManager` | `CreateBackup`, `VerifyBackup`, `RestoreBackup`, `CleanupOrphanTempFiles` | Atomic backups with SHA-256 JSON manifests |
| `DatabaseIntegrityChecker` | `CheckFile`, `FormatReport` | Validates header, catalog, page chains, and live row JSON |

---

### Buffer Pool Layer (`Strata.Core.Buffer`)
Caches disk pages in RAM frames with pinning guards, dirty-page tracking, hit-ratio telemetry, and startup page warming.

| Component | Key APIs | Responsibility |
|---|---|---|
| `BufferPoolManager` | `FetchPage`, `UnpinPage`, `FlushPage`, `FlushAll` | Fixed-capacity frame cache with LRU eviction |
| `ClockReplacer` | `Pin`, `Unpin`, `RecordAccess`, `TryPickVictim` | Second-chance circular frame selection |
| `BufferPoolTelemetry` | `CaptureSnapshot`, `EvaluateHealthWarnings`, `FormatReport` | Hit/miss ratios and read/write microsecond averages |

---

### WAL, Transactions & Concurrency (`Strata.Core.Wal` & `Transactions`)
Provides atomic commit/rollback semantics, partial WAL tail tolerance, savepoint stacks, WAL compaction, 2PL locking, and MVCC visibility.

| Component | Key APIs | Responsibility |
|---|---|---|
| `WriteAheadLog` | `OpenOrCreate`, `Append`, `ReadAllRecords`, `Truncate` | Append-only binary log with LSN & FNV-1a checksums |
| `TransactionManager` | `Begin`, `RecordInsert`, `Commit`, `Rollback`, `Recover` | Transaction lifecycle and crash Redo/Undo replay |
| `SavepointCoordinator` | `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` | Partial nested undo within an active transaction |
| `LockManager` | `TryAcquire`, `ReleaseAll`, `HasCycleFrom` | Shared/Exclusive locks with wait-for deadlock detection (`ST1401`) |
| `MvccVersionChain` | `InsertVersion`, `DeleteLatestVisible`, `ReadVisible`, `VacuumDeadVersions` | Snapshot isolation version chain & dead-tuple GC |

---

### Indexing & Catalog (`Strata.Core.Catalog` & `Index`)
Stores persisted relational schemas and maintains primary B+ Trees, secondary prefix-searchable text indexes, and composite binary keys.

| Component | Key APIs | Responsibility |
|---|---|---|
| `SchemaCatalog` | `RegisterTable`, `TryGetTable`, `SaveTo`, `LoadFrom` | Table/column schema catalog stored in root page |
| `BPlusTreeIndex` | `Insert`, `TryFind`, `RangeSearch`, `SaveToFile`, `LoadFromFile` | Order-configurable B+ Tree with persisted `.idx` file |
| `BPlusTreeIntegrityVerifier` | `Verify`, `AssertValid`, `VerifyPersistenceParity` | Verifies ascending leaf keys and pointer parity |
| `SecondaryStringIndex` | `Add`, `FindExact`, `FindByPrefix`, `FindRange` | Sorted text secondary index supporting prefix scans |
| `CompositeKeyEncoder` | `Encode`, `CompareEncoded`, `EncodePrefixBounds` | Order-preserving big-endian encoding for multi-column keys |

---

### SQL, Constraints, Execution & Optimizer (`Strata.Core.Sql`, `Execution`, `Optimizer`)
Parses SQL statements, validates constraints, computes table histograms, optimizes plans, and executes relational queries.

| Component | Key APIs | Responsibility |
|---|---|---|
| `SqlLexer` & `SqlParser` | `TokenizeAll`, `ParseStatement` | Tokenizes & parses DDL/DML/JOIN/GROUP BY/IN/`EXPLAIN` |
| `SqlExecutor` | `ExecuteSql`, `ExecuteStatement` | Runs DDL, DML, joins, aggregates, subqueries, and `EXPLAIN` |
| `VolcanoOperators` | `TableScanOperator`, `FilterOperator`, `ProjectionLimitOperator` | Streaming physical iterator operators |
| `ExternalMergeSorter` & `SortMergeJoinOperator` | `Sort`, `ExecuteEquiJoin`, `ExecuteLeftAntiJoin` | K-way external merge sort & sort-merge join |
| `QueryPlanner` & `StatisticsCollector` | `BuildPlan`, `CollectForTable`, `EstimateRangeSelectivity` | Histogram-driven cost estimation & `IndexSeek` selection |

---

### CLI & Interactive Console (`Strata.Cli`)
Provides Brazilian Portuguese CLI commands and dot-command REPL shortcuts with standardized exit codes.

| Component | Key APIs | Responsibility |
|---|---|---|
| `Program` | `Main`, `Execute` | CLI command dispatcher (`demo-lote1`, `demo-aceite`, `executar-sql`, `backup`, `restaurar`, `inspecionar`) |
| `SqlConsoleRepl` | `Run`, `RenderResult` | Interactive SQL shell with table output and error recovery |
| `ReplShortcutHandler` | `TryHandleDotCommand`, `PrintShortcuts` | `.atalhos`, `.estatisticas`, `.exportar-csv`, `.validar` |

---

</details>

## 💼 Business Rules

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Data Integrity & Validation Rules

| # | Rule | Enforcement |
|---|---|---|
| BR-01 | Database files must start with `STRT`, match `FormatVersion = 1`, and pass header FNV-1a checksum | Enforced in `PageManager.OpenOrCreate` (`ST0003`–`ST0005`) |
| BR-02 | Non-nullable columns (`IsNullable = false`) reject `NULL` values prior to disk write | Enforced in `StrataDatabase.InsertRow` & `ConstraintValidator` (`ST0202`) |
| BR-03 | Primary key and registered `UNIQUE` columns reject duplicate values across existing table rows | Enforced in `ConstraintValidator.ValidateInsert` (`ST1003`) |
| BR-04 | Registered `CHECK` rules reject out-of-range integer values before page mutation | Enforced in `ConstraintValidator.ValidateInsert` (`ST1004`) |

### Durability & Concurrency Rules

| # | Rule | Enforcement |
|---|---|---|
| BR-05 | Only transactions with a matching `WalRecordType.Commit` record survive crash recovery | Enforced in `TransactionManager.Recover` |
| BR-06 | Truncated or checksum-mismatched tail records in `.wal` are safely discarded on reopen | Enforced in `WriteAheadLog.ReadRecordsFromStream` |
| BR-07 | Wait-for cycles across `Shared`/`Exclusive` lock holders fail immediately as deadlock errors | Enforced in `LockManager.RegisterWaitAndDetectDeadlock` (`ST1401`) |
| BR-08 | Consistent backups validate SHA-256 checksums before overwriting any target database file | Enforced in `ConsistentBackupManager.RestoreBackup` (`ST0903`) |

---

</details>

## ✅ Functional Requirements

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

| ID | Requirement | Priority | Status |
|---|---|---|---|
| RF-01 | Fixed 4,096-byte page allocator and slotted-page tuple storage | 🔴 High | ✅ Implemented |
| RF-02 | Persistent table & column schema catalog (`INT`, `TEXT`, `REAL`, `BOOL`) | 🔴 High | ✅ Implemented |
| RF-03 | Buffer Pool manager with LRU, Clock replacer, pin counts, and telemetry | 🔴 High | ✅ Implemented |
| RF-04 | Append-only Write-Ahead Log with checksums and truncated-tail tolerance | 🔴 High | ✅ Implemented |
| RF-05 | Transactions (`BEGIN`, `COMMIT`, `ROLLBACK`), savepoints, and crash recovery | 🔴 High | ✅ Implemented |
| RF-06 | B+ Tree persistent disk index supporting exact lookup and range scans | 🔴 High | ✅ Implemented |
| RF-07 | Comparison of B+ Tree indexed lookup vs sequential scan on 10,000 rows | 🔴 High | ✅ Implemented |
| RF-08 | SQL lexer & recursive-descent parser (`DDL`, `DML`, `JOIN`, `GROUP BY`, `IN`) | 🔴 High | ✅ Implemented |
| RF-09 | Cost-based `QueryPlanner` with `EXPLAIN` plan tree inspection | 🔴 High | ✅ Implemented |
| RF-10 | `PRIMARY KEY`, `NOT NULL`, `UNIQUE`, and `CHECK` constraint enforcement | 🔴 High | ✅ Implemented |
| RF-11 | Table equi-width histograms & selectivity estimation | 🟡 Medium | ✅ Implemented |
| RF-12 | Volcano operators, external merge sort, sort-merge join, and hash aggregates | 🟡 Medium | ✅ Implemented |
| RF-13 | Two-phase locking with wait-for deadlock detection & MVCC snapshot chains | 🟡 Medium | ✅ Implemented |
| RF-14 | Consistent atomic backup and SHA-256 verified restore | 🔴 High | ✅ Implemented |
| RF-15 | Portuguese-BR CLI & interactive REPL with shortcuts and standardized exit codes | 🟡 Medium | ✅ Implemented |
| RF-16 | Reproducible lexical SLOC & duplicate auditor (`scripts/auditar_codigo.py`) | 🔴 High | ✅ Implemented |
| RF-17 | Mandatory scale quota (`>= 1,001` own files `>= 101` SLOC each) | 🔴 High | ⚠️ Partial |

---

</details>

## ⚡ Non-Functional Requirements

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

| ID | Category | Requirement | Target |
|---|---|---|---|
| RNF-01 | ⚡ Performance | Indexed B+ lookup on 10,000 rows visits O(log N) tree nodes | Verified <= 5 nodes visited |
| RNF-02 | 🛡️ Reliability | Reopen preserves committed transactions and drops uncommitted ones | Verified via `Batch2`, `Batch7`, `demo-aceite` |
| RNF-03 | 💾 Durability | Crash/interruption during backup or write never corrupts original file | Atomic temp write + SHA-256 manifest |
| RNF-04 | 🔍 Maintainability | Zero compiler warnings across all projects | `TreatWarningsAsErrors=true` (0 warnings) |
| RNF-05 | 📏 Code Quality | Zero duplicated files and zero files under 101 effective SLOC | Verified by `auditar_codigo.py` (`0` duplicates, `0` < 101) |
| RNF-06 | 🌐 Usability | CLI/REPL diagnostics, help, and error hints in Brazilian Portuguese | UTF-8 console output + `SqlDiagnosticSuggester` |
| RNF-07 | 🔒 Isolation | Snapshot visibility & cycle detection across concurrent transactions | `MvccVersionChain` + `LockManager` |
| RNF-08 | 🧪 Testability | Automated deterministic xUnit suite runnable offline | 62/62 passing via `dotnet test` |

---

</details>

## 🗄️ Data Model

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Entity-Relationship Diagram

```mermaid
erDiagram
    DATABASE_HEADER ||--|| SCHEMA_CATALOG : "points via CatalogRootPage"
    SCHEMA_CATALOG ||--o{ TABLE_SCHEMA : contains
    TABLE_SCHEMA ||--|{ COLUMN_DEFINITION : defines
    TABLE_SCHEMA ||--|{ SLOTTED_PAGE : "linked data pages"
    SLOTTED_PAGE ||--o{ DB_ROW : stores
    TABLE_SCHEMA ||--o| BPLUS_TREE_INDEX : "primary key index"
    WRITE_AHEAD_LOG ||--o{ WAL_RECORD : appends
    BACKUP_MANIFEST }o--|| DATABASE_HEADER : "verifies SHA-256"

    DATABASE_HEADER {
        string Magic "STRT"
        int FormatVersion "1"
        int PageCount "Total 4KB pages"
        int CatalogRootPage "PageId"
        uint Checksum "FNV-1a"
    }
    TABLE_SCHEMA {
        string Name "Case-insensitive"
        int FirstDataPageId "Head PageId"
    }
    WAL_RECORD {
        long Lsn "Monotonic sequence"
        long TransactionId "Active Tx"
        byte Type "Begin/Insert/Commit/Abort"
        uint Crc "FNV-1a"
    }
```

### On-Disk File Formats

| Artifact | Extension | Header / Integrity | Layout |
|---|---|---|---|
| Data Store | `.strata` | `STRT` (4B), Version `1` (4B), PageCount (4B), CatalogRoot (4B), FNV-1a Checksum (4B) | Sequence of 4,096-byte slotted & overflow pages |
| Write-Ahead Log | `.wal` | Frame length prefix (4B) + trailing FNV-1a CRC (4B) per record | Sequential append-only log (`Lsn`, `TxId`, `Type`, `Table`, `Key`, `Payload`) |
| B+ Index | `.idx` | Magic `0x58444953` (`SIDX`), Version `1`, Tree Order, Entry Count | Contiguous sorted 16-byte leaf entries (`Key: 8B`, `PageId: 4B`, `Slot: 4B`) |
| Backup Manifest | `.manifest.json` | `formatVersion: 1`, `databaseSha256`, `databaseSizeBytes` | JSON metadata validating paired `.strata` backup |

---

</details>

## 🔄 System Flows

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Transactional Write & Crash Recovery

```mermaid
sequenceDiagram
    autonumber
    participant C as 👤 Client / SQL
    participant TM as ⚙️ TransactionManager
    participant WAL as 📓 WriteAheadLog
    participant DB as 🗄️ StrataDatabase

    C->>TM: Begin()
    TM->>WAL: Append(Begin, LSN)
    C->>TM: RecordInsert(table, key, row)
    TM->>WAL: Append(Insert, payload + CRC)
    alt Normal Commit
        C->>TM: Commit()
        TM->>WAL: Append(Commit, LSN)
        DB->>DB: Write SlottedPage & BPlusTree
    else Crash Before Commit
        Note over WAL,DB: Reopen triggers TransactionManager.Recover(db)
        WAL-->>TM: Scan valid frames (ignore torn tail)
        TM-->>DB: Replay only Committed inserts (drop Uncommitted)
    end
```

### SQL Query Planning & Execution

```mermaid
flowchart TD
    Q["SQL Input Text"] --> LEX["SqlLexer.TokenizeAll()"]
    LEX --> PARSE["SqlParser.ParseStatement()"]
    PARSE --> OPT["LogicalOptimizerPasses.OptimizeSelect()"]
    OPT --> PLAN["QueryPlanner.BuildPlan()"]
    PLAN -->|"pk = literal"| IDX["IndexSeekPlan (cost 1.5)"]
    PLAN -->|"other predicate"| SEQ["SeqScanPlan + FilterPlan"]
    IDX --> EXEC["SqlExecutor / Volcano Pipeline"]
    SEQ --> EXEC
    EXEC --> FMT["SqlResultFormatter (Table / CSV / JSON)"]
```

### Lock State & Savepoint Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active : Begin()
    Active --> Savepoint : CreateSavepoint(name)
    Savepoint --> Active : RollbackToSavepoint(name) / ReleaseSavepoint()
    Active --> Committed : Commit() [WAL fsync]
    Active --> Aborted : Rollback() / Deadlock (ST1401)
    Committed --> [*]
    Aborted --> [*]
```

---

</details>

## 🔐 Security

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Implemented Controls

| Control | Implementation | Effect |
|---|---|---|
| Page Header Verification | FNV-1a checksum + `STRT` magic check in `PageManager` | Rejects tampered or non-strata files (`ST0003`, `ST0005`) |
| Format Version Guard | Strict `FormatVersion == 1` validation | Prevents silent misreads on schema/binary mismatches (`ST0004`, `ST0602`) |
| Backup Integrity Verification | SHA-256 hash comparison against `.manifest.json` | Aborts restoration if backup bytes were modified (`ST0903`) |
| Atomic File Replacement | Temp file `.tmp.<guid>` + `File.Move(overwrite: true)` | Protects original database during interrupted saves or backups |
| Constraint Enforcement | `ConstraintValidator` checking types, `NOT NULL`, `UNIQUE`, `CHECK` | Blocks invalid or constraint-violating records before persistence |
| Bounded Binary Reads | `WriteAheadLog.ReadRecordsFromStream` upper size check (16 MB) | Prevents OOM allocation from corrupted length prefixes |

### Known Security Limitations

> [!WARNING]
> `strata-sql` is a local single-process embedded database without built-in authentication, TLS, or at-rest encryption.

| Limitation | Risk | Mitigation path |
|---|---|---|
| No on-disk encryption | Local file readers can inspect `.strata` / `.wal` text payloads | Wrap OS folder with BitLocker/EFS or add AES-GCM page encryption |
| Single-writer file lock | External multi-process concurrent writers are blocked via `FileShare.None` | Route multi-user access through an application server |
| No SQL user roles / ACLs | Any CLI/API caller can run DDL/DML on the opened database | Enforce OS filesystem ACLs and read-only copies when needed |

---

</details>

## 🚀 Installation & Execution

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Prerequisites

- Windows 10/11 with **PowerShell 5.1**
- **.NET 10 SDK** (`dotnet --version`)
- **Python 3.14** (`python --version`) for running `scripts/auditar_codigo.py`

### Build

```powershell
# Restore using local offline NuGet cache and compile without warnings
Set-Location C:\Users\victo\Documents\projects_github\strata-sql
dotnet restore --source "$env:USERPROFILE\.nuget\packages"
dotnet build --no-restore
```

### Execution

```powershell
# Run Batch 1 persistence demo (2 rows, close, reopen, lookup by key)
dotnet run --no-build --project src/Strata.Cli -- demo-lote1

# Run full acceptance scenario (10,000 rows, B+ Tree vs Scan, Rollback, Crash Recovery)
dotnet run --no-build --project src/Strata.Cli -- demo-aceite

# Execute SQL inline against a persistent .strata file
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\meu_banco.strata "CREATE TABLE itens (id INT PRIMARY KEY, nome TEXT NOT NULL);"
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\meu_banco.strata "EXPLAIN SELECT nome FROM itens WHERE id = 1;"

# Create and verify an atomic SHA-256 backup
dotnet run --no-build --project src/Strata.Cli -- backup .\meu_banco.strata .\backups
```

| Script / Command | Purpose | Expected Exit Code |
|---|---|---|
| `scripts/demonstrar_strata.ps1` | Full build, xUnit suite, CLI E2E matrix & SLOC audit | `0` |
| `scripts/auditar_codigo.py` | Per-file lexical SLOC, duplicate hash & CSV audit | `0` |
| `strata demo-aceite` | Runs automated 10,000-row + crash recovery acceptance check | `0` |

| Build Property | Value | Effect |
|---|---|---|
| `TargetFramework` | `net10.0` | Targets .NET 10 runtime |
| `LangVersion` | `14` | Enables C# 14 language features |
| `Nullable` | `enable` | Compile-time null-safety enforcement |
| `TreatWarningsAsErrors` | `true` | Fails build on any compiler warning |

---

</details>

## 🧪 Automated Tests

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

### Test Architecture

```mermaid
flowchart LR
    U["Unit Suites (xUnit)\nSlottedPage, B+ Tree, Lexer/Parser, MVCC, Locks"] --> I["Integration Suites\nPageManager + WAL + Catalog + BufferPool"]
    I --> E2E["Acceptance & CLI E2E\n10k rows, Index vs Scan, Rollback, Crash, CLI"]
    E2E --> PS["PowerShell Runner\nscripts/demonstrar_strata.ps1"]
```

| Suite File | Focus | Key Scenarios Covered |
|---|---|---|
| `Batch1PersistenceTests.cs` | Core persistence | Create table, insert 2 rows, reopen, key lookup, corrupted header (`ST0003`), wrong version (`ST0004`) |
| `Batch2WalAndRecoveryTests.cs` | WAL & recovery | LRU frame eviction, torn WAL tail tolerance, rollback, pre/post-commit crash replay |
| `Batch3BPlusTreeTests.cs` | B+ Tree index | 10,000 keys indexed vs sequential scan comparison, range scans, `.idx` file reload |
| `Batch4SqlParserTests.cs` | SQL parsing | DDL, DML, `JOIN`, `GROUP BY`, `ORDER BY`, `LIMIT`, `IN` subqueries, AST printer |
| `Batch5PlannerAndExecutorTests.cs` | Planner & execution | Joins, `COUNT`/`SUM`, subqueries, `EXPLAIN` (`IndexSeek` vs `SeqScan`), `NOT NULL` |
| `Batch6BackupAndReplTests.cs` | Backup & REPL | Consistent backup/restore, tampered backup rejection (`ST0903`), PT-BR REPL commands |
| `Batch7AcceptanceE2ETests.cs` | Full acceptance | 10,000 persisted rows, `UPDATE`/`DELETE`, `ROLLBACK`, crash pre/post `COMMIT` |
| `Batch7StorageSubsystemsTests.cs` | Storage internals | `FreeSpaceMap`, `SlottedPageCompactor`, `OverflowPageChain`, `PageHexInspector` |
| `Batch7WalLocksAndMvccTests.cs` | Concurrency & WAL | `CheckpointManager`, `WalInspector`, `LockManager` deadlocks (`ST1401`), MVCC GC |
| `Batch7BufferAndIndexTests.cs` | Buffer & index | `ClockReplacer`, `BufferPoolTelemetry`, `BPlusTreeIntegrityVerifier`, `RangeScanCursor` |
| `Batch7OptimizerAndConstraintsTests.cs` | Optimizer & rules | `PRIMARY KEY`/`UNIQUE`/`CHECK` errors, histograms, constant folding, CSV/JSON formatters |
| `Batch7CliFullFlowTests.cs` | CLI E2E | `demo-aceite`, `executar-sql`, `backup`, `restaurar`, standardized usage/error exit codes |
| `Batch8VolcanoAndSortTests.cs` | Execution engine | Volcano scan/filter/project pipeline, external merge sort, sort-merge join, hash aggregates |
| `Batch8SecondaryAndCompositeIndexTests.cs` | Secondary keys | Prefix-search text index & big-endian composite binary key ordering |
| `Batch8SavepointWalAndIntegrityTests.cs` | Durability extras | `SavepointCoordinator`, `WalCompactor`, `DatabaseIntegrityChecker`, `PageCacheWarmer` |
| `Batch8OptimizerDiffAndJoinOrderTests.cs` | Plan comparison | Greedy join order cost estimator & physical plan diff comparisons |
| `Batch8BatchScriptAndDiagnosticsTests.cs` | Scripts & hints | Multi-statement `.sql` script splitter/runner, Levenshtein table/column suggestions, shortcuts |

### Running the Tests

```powershell
# Run full test suite without restoring
dotnet test --no-restore

# Run end-to-end verification + CLI checks + lexical SLOC audit
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/demonstrar_strata.ps1
```

---

</details>

## 📊 Metrics & Monitoring

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

| Metric | Observed Value | Tool / Source |
|---|---|---|
| Production Files (`src/`) | 47 | `scripts/auditar_codigo.py` |
| Test Files (`tests/`) | 17 | `scripts/auditar_codigo.py` |
| Script Files (`scripts/`) | 2 | `scripts/auditar_codigo.py` |
| Total Own Code Files | 66 | `INVENTARIO_ARQUIVOS.csv` |
| Combined Effective SLOC | 8,600+ | `scripts/auditar_codigo.py` |
| Files Below 101 SLOC | 0 | `scripts/auditar_codigo.py` |
| Duplicate Hash Groups | 0 | `scripts/auditar_codigo.py` |
| Automated Tests Passing | 62 / 62 | `dotnet test --no-restore` |

| Runtime Signal | Provider | Output |
|---|---|---|
| Buffer Pool Hit Ratio & Latency | `BufferPoolTelemetry` | Hits, misses, hit %, average read/write microseconds |
| WAL Health & Open Tx Count | `WalInspector` | Strict monotonic LSN status and unclosed Tx list |
| Physical Page Fragmentation | `FreeSpaceMap` / `PageHexInspector` | Non-zero occupancy % and compaction candidates |

```powershell
# Run lexical audit and inspect individual database integrity
python scripts/auditar_codigo.py
dotnet run --no-build --project src/Strata.Cli -- inspecionar .\meu_banco.strata
```

| Exit Code | Constant | Meaning |
|---|---|---|
| `0` | `Program.ExitOk` | Operation completed cleanly |
| `1` | `Program.ExitError` | Storage, SQL, constraint, or integrity failure |
| `2` | `Program.ExitUsageError` | Invalid CLI arguments or unknown command |
| `3` | `Program.ExitIoError` | Missing file or filesystem I/O failure |

---

</details>

## ⚠️ Known Limitations

<details>
<summary>▶️ <strong>Click to expand / collapse this section</strong></summary>

> [!IMPORTANT]
> While all core relational features and acceptance tests pass (`62/62`), the strict 1,001-file scale target (`python scripts/auditar_codigo.py --estrito`) is not yet reached (`66 / 1,001` files).

| Category | Issue | Status |
|---|---|---|
| Scale Quota | `auditar_codigo.py --estrito` requires 1,001 own files >= 101 SLOC (`66` implemented so far) | ⚠️ Open |
| Language Adaptation | Implemented in C# 14 / .NET 10 because `rustc`/`cargo` are absent on the Windows host | ➕ Intentional |
| SQL Grammar Scope | Single-column primary key fast path (`IndexSeekPlan`) vs secondary indexes evaluated manually | ⚠️ Open |
| DDL Alteration | `ALTER TABLE` / `DROP TABLE` not yet wired into `SqlExecutor` | ⚠️ Open |
| Concurrency Access | Single-process exclusive lock (`FileShare.None`) on `.strata` files | ➕ Intentional |
| Persistence Atomicity | Corrupted header/version rejection and consistent SHA-256 backup verified | ✅ Fixed |
| SLOC Quality | Every file satisfies individual `>= 101` SLOC with zero duplicates | ✅ Fixed |
| Acceptance Scenario | 10,000 rows, B+ vs scan, rollback, crash pre/post commit verified E2E | ✅ Fixed |

> [!TIP]
> The highest-value next step is continuing modular batch expansion (Lote 9+) to reach 1,001 own files (`>= 101` SLOC each) and pass `python scripts/auditar_codigo.py --estrito`.

---

</details>

<div align="center">

---

### 🗄️ strata-sql

*Durable pages, predictable plans, zero guesswork.*

![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square)
![xUnit](https://img.shields.io/badge/Tests-62%2F62-brightgreen?style=flat-square)
![Warnings](https://img.shields.io/badge/Warnings-0-success?style=flat-square)

<br/>

```
"Logs remember what memory forgets;
indexes turn full scans into single steps."
```

</div>
