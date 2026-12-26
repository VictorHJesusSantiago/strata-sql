# Módulos — `strata-sql`

| Camada | Arquivos Principais | Responsabilidade |
|---|---|---|
| Storage | `PageManager.cs`, `SlottedPage.cs`, `FreeSpaceMap.cs`, `SlottedPageCompactor.cs`, `OverflowPageChain.cs`, `PageHexInspector.cs`, `ConsistentBackupManager.cs`, `DatabaseIntegrityChecker.cs`, `PageCacheWarmer.cs` | Gerência de páginas 4 KB, desfragmentação, overflow, integridade física e backup SHA-256 |
| Buffer | `BufferPoolManager.cs`, `ClockReplacer.cs`, `BufferPoolTelemetry.cs` | Cache de páginas em RAM, substituição LRU/Clock e telemetria |
| WAL & Tx | `WriteAheadLog.cs`, `CheckpointManager.cs`, `WalInspector.cs`, `WalCompactor.cs`, `TransactionManager.cs`, `LockManager.cs`, `MvccVersionChain.cs`, `SavepointCoordinator.cs` | Registro antecipado, checkpoints, compactação, savepoints, recovery redo/undo, bloqueios 2PL e MVCC |
| Index & Catalog | `SchemaCatalog.cs`, `BPlusTreeIndex.cs`, `BPlusTreeIntegrityVerifier.cs`, `RangeScanCursor.cs`, `SecondaryStringIndex.cs`, `CompositeKeyEncoder.cs` | Catálogo relacional, árvore B+, índices secundários de texto e chaves compostas ordenáveis |
| Execution & Optimizer | `VolcanoOperators.cs`, `ExternalMergeSorter.cs`, `SortMergeJoinOperator.cs`, `HashAggregateOperator.cs`, `QueryPlanner.cs`, `LogicalOptimizerPasses.cs`, `StatisticsCollector.cs`, `JoinOrderCostEstimator.cs`, `QueryPlanDiffTool.cs` | Operadores físicos Volcano, merge sort externo, junções, agregações, histogramas e comparativo de planos |
| SQL & Constraints | `SqlLexer.cs`, `SqlAst.cs`, `SqlParser.cs`, `SqlExecutor.cs`, `ConstraintValidator.cs`, `SqlResultFormatter.cs`, `SqlBatchScriptRunner.cs`, `SqlDiagnosticSuggester.cs` | Análise léxica/sintática SQL, restrições, lotes SQL, sugestões e formatação tabular/CSV/JSON |
| CLI & Scripts | `Program.cs`, `SqlConsoleRepl.cs`, `ReplShortcutHandler.cs`, `auditar_codigo.py`, `demonstrar_strata.ps1` | CLI PT-BR, console interativo com atalhos, demonstração E2E e auditoria léxica |
