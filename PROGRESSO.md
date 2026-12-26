# Progresso — `strata-sql`

## Resumo Atual (Lote 8 Concluído)
- **Lote 1 (`T1`)**: `PageManager`, `SlottedPage`, `SchemaCatalog`, `StrataDatabase`, CLI inicial, auditor léxico (`scripts/auditar_codigo.py`) e `Batch1PersistenceTests`.
- **Lote 2 (`T2`)**: `BufferPoolManager`, `WriteAheadLog`, `TransactionManager` e `Batch2WalAndRecoveryTests`.
- **Lote 3 (`T3`)**: `BPlusTreeIndex` (10.000 chaves, faixa e persistência binária) e `Batch3BPlusTreeTests`.
- **Lote 4 (`T4`)**: `SqlLexer`, `SqlAst`/`SqlAstPrinter`, `SqlParser` e `Batch4SqlParserTests`.
- **Lote 5 (`T5`)**: `QueryPlanner` (`EXPLAIN` IndexSeek vs SeqScan, HashJoin, Aggregate, SortLimit), `SqlExecutor` e `Batch5PlannerAndExecutorTests`.
- **Lote 6 (`T6`)**: `ConsistentBackupManager`, `SqlConsoleRepl`, `scripts/demonstrar_strata.ps1` e `Batch6BackupAndReplTests`.
- **Lote 7 (`T7`)**: `ConstraintValidator`, `FreeSpaceMap`, `SlottedPageCompactor`, `OverflowPageChain`, `PageHexInspector`, `CheckpointManager`, `WalInspector`, `LockManager`, `MvccVersionChain`, `ClockReplacer`, `BufferPoolTelemetry`, `BPlusTreeIntegrityVerifier`, `RangeScanCursor`, `StatisticsCollector`, `LogicalOptimizerPasses`, `SqlResultFormatter`, subcomandos `demo-aceite`/`executar-sql`/`backup`/`restaurar` e 6 suítes de testes (`47/47`).
- **Lote 8 (`T8`)**:
  - Execução física e ordenação: `VolcanoOperators.cs` (`TableScanOperator`, `FilterOperator`, `ProjectionLimitOperator`), `ExternalMergeSorter.cs`, `SortMergeJoinOperator.cs`, `HashAggregateOperator.cs`.
  - Indexação estendida: `SecondaryStringIndex.cs`, `CompositeKeyEncoder.cs`.
  - Transações, WAL e Armazenamento: `SavepointCoordinator.cs`, `WalCompactor.cs`, `DatabaseIntegrityChecker.cs`, `PageCacheWarmer.cs`.
  - Otimizador, Scripts SQL e CLI: `JoinOrderCostEstimator.cs`, `QueryPlanDiffTool.cs`, `SqlBatchScriptRunner.cs`, `SqlDiagnosticSuggester.cs`, `ReplShortcutHandler.cs`.
  - Testes (5 suítes): `Batch8VolcanoAndSortTests.cs`, `Batch8SecondaryAndCompositeIndexTests.cs`, `Batch8SavepointWalAndIntegrityTests.cs`, `Batch8OptimizerDiffAndJoinOrderTests.cs`, `Batch8BatchScriptAndDiagnosticsTests.cs`.

## Próxima Ação Exata ao Retomar
- Expandir **Lote 9 (`T9`)** em diante (limite de 25 arquivos por lote com `>= 101` SLOC individuais, sem duplicatas) adicionando operadores físicos avançados, subconsultas correlacionadas, replicação WAL, particionamento por faixa/hash e suítes correspondentes até atingir a meta estrita de `1.001` arquivos próprios (`101.101` SLOC) em `python scripts/auditar_codigo.py --estrito`.

## Lote 9 (`B09` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `86/86` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes)**:
  - `Catalog/MultiSchema`: `MultiSchemaRegistry.cs`, `ViewDefinitionManager.cs`, `SequenceGeneratorEngine.cs`, `SynonymResolver.cs`, `DefaultValueEvaluator.cs` + `MultiSchemaCatalogTests.cs`.
  - `Catalog/Partitioning`: `PartitionMetadataStore.cs`, `RangePartitionRouter.cs`, `HashPartitionRouter.cs`, `ListPartitionRouter.cs`, `PartitionPruningAnalyzer.cs` + `PartitioningTests.cs`.
  - `Catalog/MaterializedViews`: `MaterializedViewRegistry.cs`, `MaterializedViewRefresher.cs`, `DependencyGraphResolver.cs`, `CascadeDropPlanner.cs`, `SchemaMigrationHistory.cs` + `MaterializedViewsTests.cs`.
  - `Catalog/SecurityDiff`: `CollationRegistry.cs`, `ColumnPrivilegeMatrix.cs`, `ComputedColumnEvaluator.cs`, `SchemaDiffCalculator.cs`, `TableOwnershipTracker.cs` + `CatalogSecurityDiffTests.cs`.
- **Contagens exatas ao final do B09**:
  - Produção: `67` arquivos, `13800` SLOC
  - Testes: `21` arquivos, `2767` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `90` arquivos próprios, `16845` SLOC
  - Suíte de testes (`dotnet test --no-build`): `86` passados, `0` falhas, `0` ignorados (`86` total)

## Lote 10 (`B10` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `108/108` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Extended SQL Types: Decimal128, Temporal, JSONB, UUID/Misc)**:
  - `DataTypes/Decimal`: `CurrencyPrecisionHelper.cs`, `Decimal128Arithmetic.cs`, `DecimalFormattingCodec.cs`, `NumericOverflowGuard.cs`, `RoundingModePolicy.cs` + `DecimalTypesTests.cs`.
  - `DataTypes/Temporal`: `DateCalendarEngine.cs`, `DatePartExtractor.cs`, `Iso8601Parser.cs`, `TimeIntervalArithmetic.cs`, `TimestampUtcConverter.cs` + `TemporalTypesTests.cs`.
  - `DataTypes/Jsonb`: `JsonArrayUnnester.cs`, `JsonBinaryEncoder.cs`, `JsonObjectMerger.cs`, `JsonPathQueryEngine.cs`, `JsonSchemaValidator.cs` + `JsonbTypesTests.cs`.
  - `DataTypes/Misc`: `BinaryBlobSliceCodec.cs`, `BitStringOperations.cs`, `EnumTypeRegistry.cs`, `TypeCoercionMatrix.cs`, `UuidGeneratorV4AndV7.cs` + `BinaryEnumTypesTests.cs`.
- **Contagens exatas ao final do B10**:
  - Produção: `87` arquivos, `24403` SLOC
  - Testes: `25` arquivos, `3856` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `114` arquivos próprios, `28537` SLOC
  - Suíte de testes (`dotnet test --no-build`): `108` passados, `0` falhas, `0` ignorados (`108` total)

## Lote 11 (`B11` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `130/130` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada para qualificação explícita de `System.Math` onde havia colisão com o namespace `Strata.Core.Functions.Math`.
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Scalar & Window SQL Built-in Function Library)**:
  - `Functions/Math`: `BitwiseScalarFunctions.cs`, `MathScalarFunctions.cs`, `RandomAndSeedFunctions.cs`, `StatisticalWindowHelpers.cs`, `TrigonometricEvaluator.cs` + `MathFunctionsTests.cs`.
  - `Functions/Strings`: `FormatMaskRenderer.cs`, `RegexMatchFunctions.cs`, `SoundexAndPhoneticHelper.cs`, `StringScalarFunctions.cs`, `UnicodeSlugNormalizer.cs` + `StringFunctionsTests.cs`.
  - `Functions/Conversion`: `Base64HexFunctions.cs`, `CoalesceNullIfFunctions.cs`, `ConditionalCaseEvaluator.cs`, `HashDigestFunctions.cs`, `TypeCastConverter.cs` + `ConversionFunctionsTests.cs`.
  - `Functions/Window`: `AggregateAccumulatorFactory.cs`, `FunctionOverloadResolver.cs`, `ScalarFunctionRegistry.cs`, `WindowFrameBoundary.cs`, `WindowFunctionEvaluator.cs` + `WindowFunctionsTests.cs`.
- **Contagens exatas ao final do B11**:
  - Produção: `107` arquivos, `34755` SLOC
  - Testes: `29` arquivos, `4952` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `138` arquivos próprios, `39985` SLOC
  - Suíte de testes (`dotnet test --no-build`): `130` passados, `0` falhas, `0` ignorados (`130` total)

## Lote 12 (`B12` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `157/157` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `BitmapExtentAllocator.cs`/`ExtentsTests.cs` (renomeado método `FreePages` para `FreePageRange` para eliminar colisão com a propriedade `FreePages`) e em `PageTornWriteDetector.cs` (`expectedPageId.Value.Value` para comparação de `int` com `PageId?`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Storage Codecs, Page Compression, Checksums & Extent Allocation)**:
  - `Storage/Codecs`: `FixedWidthSlotLayout.cs`, `NullBitmapPacker.cs`, `RowTupleBinaryCodec.cs`, `StorageFormatUpgrader.cs`, `VarIntLeb128Serializer.cs` + `TupleCodecsTests.cs`.
  - `Storage/Compression`: `DeltaIntegerEncoder.cs`, `DictionaryPageEncoder.cs`, `Lz4LitePageCompressor.cs`, `PrefixStringCompressor.cs`, `RunLengthColumnEncoder.cs` + `PageCompressionTests.cs`.
  - `Storage/Checksums`: `Crc32CastagnoliChecksum.cs`, `PageAlignmentValidator.cs`, `PageTornWriteDetector.cs`, `SparsePageSerializer.cs`, `XxHash64Verifier.cs` + `ChecksumsTests.cs`.
  - `Storage/Extents`: `BitmapExtentAllocator.cs`, `DirectIoBufferAligner.cs`, `ExtentDirectoryManager.cs`, `ReadAheadPrefetchPlanner.cs`, `TempSpillFileManager.cs` + `ExtentsTests.cs`.
- **Contagens exatas ao final do B12**:
  - Produção: `127` arquivos, `43556` SLOC
  - Testes: `33` arquivos, `6244` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `162` arquivos próprios, `50078` SLOC
  - Suíte de testes (`dotnet test --no-build`): `157` passados, `0` falhas, `0` ignorados (`157` total)

## Lote 13 (`B13` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `192/192` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Buffer Pool Eviction Algorithms, Flush Watermarks & Cache Analytics)**:
  - `Buffer/Eviction`: `ArcCacheReplacer.cs`, `LfuTinyLfuSketch.cs`, `LruKReplacer.cs`, `PriorityFramePinnedPool.cs`, `TwoQueueReplacer.cs` + `EvictionPoliciesTests.cs`.
  - `Buffer/Flush`: `BackgroundFlushPlanner.cs`, `DirtyPageWatermarkController.cs`, `IoThrottleController.cs`, `ReadPrefetchQueue.cs`, `WriteCoalescingBatcher.cs` + `FlushAndIoTests.cs`.
  - `Buffer/Analytics`: `BufferAdvisorReport.cs`, `BufferHitRateHistogram.cs`, `CacheThrashingDetector.cs`, `PageTemperatureClassifier.cs`, `WorkingSetEstimator.cs` + `BufferAnalyticsTests.cs`.
  - `Buffer/Concurrency`: `BufferMemoryBudgeter.cs`, `BufferPoolPartitioner.cs`, `ColdStartWarmupProfile.cs`, `FrameLatchCoordinator.cs`, `PinLeakDetector.cs` + `BufferConcurrencyTests.cs`.
- **Contagens exatas ao final do B13**:
  - Produção: `147` arquivos, `51840` SLOC
  - Testes: `37` arquivos, `7712` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `186` arquivos próprios, `59830` SLOC
  - Suíte de testes (`dotnet test --no-build`): `192` passados, `0` falhas, `0` ignorados (`192` total)

## Lote 14 (`B14` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `227/227` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `WalStreamChecksumFraming.cs` (`System.Buffer.BlockCopy`), `WalCompressionFilter.cs` (`payload.AsSpan().ToArray()`), `WalRetentionPolicy.cs` (`s.IsSealed && !s.IsArchived` no cálculo de `archiverPin`) e `GroupCommitTests.cs` (registro prévio do slot `"s1"` antes do teste de regressão de LSN).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — ARIES Three-Phase Recovery, PITR, Log Shipping & Group Commit)**:
  - `Wal/Aries`: `AriesThreePhaseEngine.cs`, `CompensationLogWriter.cs`, `DirtyPageTableBuilder.cs`, `FuzzyCheckpointWriter.cs`, `TransactionTableSnapshot.cs` + `AriesRecoveryTests.cs`.
  - `Wal/GroupCommit`: `CorruptFrameQuarantine.cs`, `SyncCommitFencePolicy.cs`, `WalCompressionFilter.cs`, `WalGroupCommitBuffer.cs`, `WalRetentionPolicy.cs` + `GroupCommitTests.cs`.
  - `Wal/Pitr`: `LogShippingManifest.cs`, `PointInTimeRecoveryPlanner.cs`, `StopAtTimestampFilter.cs`, `WalArchiveSegmentManager.cs`, `WalSegmentRotator.cs` + `WalPitrTests.cs`.
  - `Wal/Replication`: `ReplicationLagMonitor.cs`, `ReplicationSlotTracker.cs`, `StandbyApplyCoordinator.cs`, `WalReplicationPublisher.cs`, `WalStreamChecksumFraming.cs` + `WalReplicationTests.cs`.
- **Contagens exatas ao final do B14**:
  - Produção: `167` arquivos, `62742` SLOC
  - Testes: `41` arquivos, `9447` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `210` arquivos próprios, `72467` SLOC
  - Suíte de testes (`dotnet test --no-build`): `227` passados, `0` falhas, `0` ignorados (`227` total)
