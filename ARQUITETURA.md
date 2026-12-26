# Arquitetura — `strata-sql`

1. **Armazenamento em Disco (`Strata.Core/Storage`)**: `PageManager` (páginas fixas 4.096 B, cabeçalho `STRT`, FNV-1a), `SlottedPage`, `SlottedPageCompactor`, `FreeSpaceMap`, `OverflowPageChain`, `PageHexInspector` e `ConsistentBackupManager`.
2. **Buffer Pool (`Strata.Core/Buffer`)**: `BufferPoolManager` (LRU, pin/unpin, dirty flush), `ClockReplacer` (Segunda Chance) e `BufferPoolTelemetry`.
3. **WAL & Transações (`Strata.Core/Wal`, `Strata.Core/Transactions`)**: `WriteAheadLog`, `CheckpointManager`, `WalInspector`, `TransactionManager` (Redo/Undo), `LockManager` (2PL + grafo de espera contra deadlocks) e `MvccVersionChain`.
4. **Índices & Catálogo (`Strata.Core/Index`, `Strata.Core/Catalog`)**: `SchemaCatalog`, `BPlusTreeIndex` (ordem configurável, faixa e persistência), `BPlusTreeIntegrityVerifier` e `RangeScanCursor`.
5. **SQL, Restrições & Otimizador (`Strata.Core/Sql`, `Strata.Core/Constraints`, `Strata.Core/Optimizer`)**: `SqlLexer`, `SqlAst`/`SqlAstPrinter`, `SqlParser`, `SqlExecutor`, `ConstraintValidator`, `QueryPlanner`, `LogicalOptimizerPasses`, `StatisticsCollector` e `SqlResultFormatter`.
6. **Interface CLI/REPL (`Strata.Cli`)**: `Program` e `SqlConsoleRepl` em português do Brasil com códigos de saída padronizados.
