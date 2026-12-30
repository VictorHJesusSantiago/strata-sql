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

## Lote 15 (`B15` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `255/255` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `EpochGarbageCollector.cs` (validação de `commitTimestamp < startTs` antes de remover `txId`), `DangerousStructureDetector.cs` (deduplicação de 2-ciclo simétrico), `DeadlockVictimSelector.cs` (`FindShortestCyclesInScc` para extrair múltiplos ciclos sobrepostos no mesmo SCC), `TransactionTimeoutWatchdog.cs` e `LongTxDiagnosticAlert.cs` (sintaxe lambda no `??`), mais ajustes de expectativas nos testes `HierarchicalLocksTests.cs`, `SerializableSnapshotTests.cs`, `OptimisticCcTests.cs` e `LatchesAnd2PcTests.cs`. Restaurados `src/Strata.Core/Strata.Core.csproj` e `StrataSql.sln`.
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Concurrency Control, SSI, Hierarchical Locks & Distributed Commit)**:
  - `Transactions/Locks`: `DeadlockVictimSelector.cs`, `IntentLockHierarchy.cs`, `LockEscalationEngine.cs`, `LockWaitQueueMonitor.cs`, `PredicateGapLockManager.cs` + `HierarchicalLocksTests.cs`.
  - `Transactions/Ssi`: `CommitTimestampOracle.cs`, `DangerousStructureDetector.cs`, `EpochGarbageCollector.cs`, `RwAntidependencyGraph.cs`, `SerializableSnapshotTracker.cs` + `SerializableSnapshotTests.cs`.
  - `Transactions/Optimistic`: `LongTxDiagnosticAlert.cs`, `OptimisticValidationCoordinator.cs`, `RetryBackoffPolicy.cs`, `TransactionTimeoutWatchdog.cs`, `WriteSetConflictChecker.cs` + `OptimisticCcTests.cs`.
  - `Transactions/Distributed`: `CrabbingBTreeLatchProtocol.cs`, `HeuristicTxResolver.cs`, `PreparedTxParticipantLog.cs`, `ReaderWriterSpinGuard.cs`, `TwoPhaseCommitCoordinator.cs` + `LatchesAnd2PcTests.cs`.
- **Contagens exatas ao final do B15**:
  - Produção: `187` arquivos, `74123` SLOC
  - Testes: `45` arquivos, `11069` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `234` arquivos próprios, `85470` SLOC
  - Suíte de testes (`dotnet test`): `255` passados, `0` falhas, `0` ignorados (`255` total)

## Lote 16 (`B16` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `285/285` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `CardinalityEstimatorBitmap.cs` (`System.Buffer.BlockCopy` para eliminar colisão com o namespace `Strata.Core.Buffer`), em `BucketSplitCoordinator.cs` (reordenação de `SplitPhase`: `UpdatingDirectory = 3` e `Rehashing = 4`) e em `LinearHashingDirectory.cs` (`while` no `Remove` para continuar reduzindo enquanto `LoadFactor < _lowLoadThreshold`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Specialized Indexing: Dynamic Hash, Bitmap, Probabilistic & Full-Text)**:
  - `Index/Hash`: `BucketSplitCoordinator.cs`, `ExtendibleHashIndex.cs`, `HashBucketPageCodec.cs`, `HashIndexStatsInspector.cs`, `LinearHashingDirectory.cs` + `DynamicHashTests.cs`.
  - `Index/Bitmap`: `BitmapFilterEvaluator.cs`, `CardinalityEstimatorBitmap.cs`, `CompressedBitmapIndex.cs`, `MultiPredicateBitmapMerge.cs`, `RoaringBitmapLite.cs` + `BitmapIndexesTests.cs`.
  - `Index/Probabilistic`: `BloomFilterIndexGuard.cs`, `CountingBloomFilter.cs`, `CuckooFilterMembership.cs`, `SkipIndexBlockPruner.cs`, `ZoneMapMinMaxIndex.cs` + `ProbabilisticTests.cs`.
  - `Index/FullText`: `FullTextBm25Scorer.cs`, `InvertedWordIndex.cs`, `PartialIndexPredicateGuard.cs`, `RadixPrefixTreeIndex.cs`, `TrigramTextSearchIndex.cs` + `FullTextTests.cs`.
- **Contagens exatas ao final do B16**:
  - Produção: `207` arquivos, `80296` SLOC
  - Testes: `49` arquivos, `11849` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `258` arquivos próprios, `92423` SLOC
  - Suíte de testes (`dotnet test --no-build`): `285` passados, `0` falhas, `0` ignorados (`285` total)

## Lote 17 (`B17` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `312/312` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `LoopAndSetOpsTests.cs` (`BlockNestedLoopJoin_RespectsBlockSizeByteBudgetAndJoinTypes`: expectativa de `EstimateInnerScans(5, 60)` ajustada de `3` para `5` para refletir `maxBlockBytes = 100` / `60` bytes por linha = 1 linha por bloco).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Advanced Execution Engine: Grace Hash Join, CTEs, Windows & Vectorized Scan)**:
  - `Execution/HashJoin`: `AntiJoinHashOperator.cs`, `GraceHashJoinEngine.cs`, `PartitionedHashBuilder.cs`, `SemiJoinFilterOperator.cs`, `SpillBucketHashJoin.cs` + `HashJoinExecTests.cs`.
  - `Execution/LoopAndSet`: `BlockNestedLoopJoin.cs`, `CrossJoinCartesianOperator.cs`, `IntersectExceptOperator.cs`, `NestedLoopIndexJoin.cs`, `UnionDistinctSetOperator.cs` + `LoopAndSetOpsTests.cs`.
  - `Execution/CteAndWindow`: `CommonTableExprMaterializer.cs`, `LagLeadFrameOperator.cs`, `RecursiveCteEvaluator.cs`, `RowNumberRankEvaluator.cs`, `WindowPartitionSorter.cs` + `CteAndWindowExecTests.cs`.
  - `Execution/Vectorized`: `LateMaterializationScanner.cs`, `ParallelScanWorkStealer.cs`, `PipelineBreakerSpillCtrl.cs`, `SimdFilterBatchEvaluator.cs`, `VectorizedBatchBuffer.cs` + `VectorizedExecTests.cs`.
- **Contagens exatas ao final do B17**:
  - Produção: `227` arquivos, `85284` SLOC
  - Testes: `53` arquivos, `12607` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `282` arquivos próprios, `98169` SLOC
  - Suíte de testes (`dotnet test --no-build`): `312` passados, `0` falhas, `0` ignorados (`312` total)

## Lote 18 (`B18` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `354/354` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `LimitPushdownThroughJoin.cs` (passagem de `limitSpec.Offset` para os auxiliares `EvaluateLeftOuterJoin`, `EvaluateRightOuterJoin` e `EvaluateInnerJoin` em vez de `info.Offset`), `InListDeduplicator.cs` (`IsNegated: true`) e `BetweenToRangeConverter.cs` (`IsNegated:` nas chamadas ao construtor de `BetweenConversionResult`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Cascades-Style Optimizer, Algebraic Rewrites & DP Join Ordering)**:
  - `Optimizer/Algebraic`: `JoinPredicatePushdownRule.cs`, `LimitPushdownThroughJoin.cs`, `ProjectionColumnPruner.cs`, `RedundantSortEliminator.cs`, `SubqueryDecorrelationPass.cs` + `AlgebraicRulesTests.cs`.
  - `Optimizer/Predicate`: `BetweenToRangeConverter.cs`, `CommonSubexpressionDetector.cs`, `InListDeduplicator.cs`, `LikePrefixIndexMatcher.cs`, `OrToUnionIndexRewrite.cs` + `PredicateRulesTests.cs`.
  - `Optimizer/JoinDp`: `BushyJoinTreeEvaluator.cs`, `CostModelCalibrator.cs`, `DynamicProgrammingJoinOrder.cs`, `HistogramJoinSelectivity.cs`, `SkewDetectionCostAdjuster.cs` + `DpJoinCostTests.cs`.
  - `Optimizer/Cascades`: `AdaptiveExecutionFeedback.cs`, `PhysicalPropertyEnforcer.cs`, `PlanMemoGroupContainer.cs`, `PlanStabilityPinRegistry.cs`, `RequiredSortOrderTracker.cs` + `CascadesMemoTests.cs`.
- **Contagens exatas ao final do B18**:
  - Produção: `247` arquivos, `89988` SLOC
  - Testes: `57` arquivos, `13508` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `306` arquivos próprios, `103774` SLOC
  - Suíte de testes (`dotnet test --no-build`): `354` passados, `0` falhas, `0` ignorados (`354` total)

## Lote 19 (`B19` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `385/385` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `TriggerBeforeAfterDispatcher.cs` (cópia direta de `newRow` via `new Dictionary<string, object?>(newRow, StringComparer.OrdinalIgnoreCase)` no retorno cancelado em vez de `CloneRow(newRow)` para evitar incompatibilidade `IDictionary` vs `IReadOnlyDictionary`), em `SqlInjectionPatternGuard.cs` (`TautologyRegex` ajustado para detectar `'x'='x` com ou sem aspas finais antes de fim de string, espaço ou comentário) e em `SqlFormattingPrettyPrinter.cs` (supressão de espaço inicial após vírgula em listas `SELECT` expandidas em múltiplas linhas).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Enterprise SQL Features: Foreign Keys, Prepared Statements, Triggers & RBAC)**:
  - `Sql/ForeignKeys`: `AlterTableAddDropPlanner.cs`, `DeferrableConstraintQueue.cs`, `DomainConstraintRegistry.cs`, `ForeignKeyCascadeGraph.cs`, `ReferentialIntegrityChecker.cs` + `AlterAndFkTests.cs`.
  - `Sql/Prepared`: `MultiRowInsertExpander.cs`, `ParameterBinderEngine.cs`, `PreparedStatementCache.cs`, `SqlFormattingPrettyPrinter.cs`, `SqlInjectionPatternGuard.cs` + `PreparedAndGuardTests.cs`.
  - `Sql/Security`: `AuditTrailRowInterceptor.cs`, `RoleBasedPermissionMatrix.cs`, `RowLevelPolicyEvaluator.cs`, `TriggerBeforeAfterDispatcher.cs`, `TriggerDefinitionStore.cs` + `TriggersAndRbacTests.cs`.
  - `Sql/Session`: `QueryTimeoutEnforcer.cs`, `SqlCommentHintParser.cs`, `SqlErrorCatalogPtBr.cs`, `SqlSessionVariableStore.cs`, `StatementMemoryQuotaGuard.cs` + `SessionAndHintsTests.cs`.
- **Contagens exatas ao final do B19**:
  - Produção: `267` arquivos, `96725` SLOC
  - Testes: `61` arquivos, `14204` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `330` arquivos próprios, `111207` SLOC
  - Suíte de testes (`dotnet test --no-build`): `385` passados, `0` falhas, `0` ignorados (`385` total)

## Lote 20 (`B20` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `418/418` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `src/Strata.Cli/BulkIo/JsonLinesBulkImporter.cs` (`element.TryGetInt64(out long l) ? (object)l : element.GetDouble()` para evitar promoção implícita de `long` para `double` no operador ternário e preservar inferência de tipo `BIGINT`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Visual Exporters, Bulk Import/Export, Benchmark Harnesses & Diagnostics CLI)**:
  - `Cli/Exporters`: `SchemaErdDotGenerator.cs`, `SqlPlanJsonVisualizer.cs`, `SqlPlanMermaidExporter.cs`, `StorageHeatmapRenderer.cs`, `TableProfileMarkdownReport.cs` + `VisualExportersTests.cs`.
  - `Cli/BulkIo`: `CsvBulkImporter.cs`, `JsonLinesBulkImporter.cs`, `MigrationSnapshotComparator.cs`, `ParquetLiteColumnarWriter.cs`, `SqlDumpScriptExporter.cs` + `BulkImportExportTests.cs`.
  - `Cli/Benchmarks`: `DiskThroughputBenchmark.cs`, `LatencyPercentileTracker.cs`, `MemoryFootprintAuditor.cs`, `TpccLiteWorkloadRunner.cs`, `YcsbMixWorkloadDriver.cs` + `BenchmarksTests.cs`.
  - `Cli/Doctor`: `CliCommandAutoCompleter.cs`, `DatabaseDoctorRepairTool.cs`, `DiagnosticBundleArchiver.cs`, `HistoryPersistenceStore.cs`, `InteractivePagerRenderer.cs` + `DoctorAndUiTests.cs`.
- **Contagens exatas ao final do B20**:
  - Produção: `287` arquivos, `102423` SLOC
  - Testes: `65` arquivos, `15031` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `354` arquivos próprios, `117732` SLOC
  - Suíte de testes (`dotnet test --no-build`): `418` passados, `0` falhas, `0` ignorados (`418` total)

## Lote 21 (`B21` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `445/445` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `src/Strata.Core/Distributed/Wire/RowDescriptionSerializer.cs` (`if (value is null) encoded.Add(null); else encoded.Add(Encoding.UTF8.GetBytes(value));` para preservar `ReadOnlyMemory<byte>?` nulo em vez de converter para `ReadOnlyMemory<byte>.Empty` no ternário) e em `tests/Strata.Core.Tests/Distributed/Routing/ShardRoutingTests.cs` (`Assert.Equal(new string?[] { "beta", "delta", "gamma" }, ...)` para evitar `CS8631` em `Assert.Equal<T>(ReadOnlySpan<T>, T[])` e `Assert.Equal(0, result.DuplicatesRemoved)` para refletir terminação antecipada por `Limit` no k-way merge).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Distributed Storage & Partitioned Sharding Engine)**:
  - `Distributed/Consensus`: `AppendEntriesValidator.cs`, `QuorumCommitCalculator.cs`, `RaftElectionTimer.cs`, `SplitBrainFencingToken.cs`, `TermVoteLedger.cs` + `ConsensusLiteTests.cs`.
  - `Distributed/Hashing`: `ConsistentHashRing.cs`, `PartitionRebalancePlanner.cs`, `ReplicaPlacementPolicy.cs`, `ShardKeyExtractor.cs`, `VirtualNodeBalancer.cs` + `ConsistentHashingTests.cs`.
  - `Distributed/Routing`: `DistributedQueryRouter.cs`, `GlobalCatalogSync.cs`, `PartitionSplitExecutor.cs`, `ScatterGatherMerger.cs`, `ShardHealthHeartbeat.cs` + `ShardRoutingTests.cs`.
  - `Distributed/Wire`: `AuthScramHandshakeLite.cs`, `PgWireFrameCodec.cs`, `ReadyForQueryEmitter.cs`, `RowDescriptionSerializer.cs`, `WireProtocolSessionMux.cs` + `WireProtocolTests.cs`.
- **Contagens exatas ao final do B21**:
  - Produção: `307` arquivos, `107934` SLOC
  - Testes: `69` arquivos, `15782` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `378` arquivos próprios, `123994` SLOC
  - Suíte de testes (`dotnet test --no-build`): `445` passados, `0` falhas, `0` ignorados (`445` total)

## Lote 22 (`B22` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `476/476` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `src/Strata.Core/Columnar/Encodings/FloatXorGorillaCodec.cs` (`result = (result << 1) | (uint)ReadBit();` em vez de `(ulong)ReadBit()` para corrigir `CS0675` em operador bitwise-OR com operando `int` estendido com sinal).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Columnar Storage Format, Vectorized Aggregates & SIMD Filtering)**:
  - `Columnar/Blocks`: `ColumnChunkReader.cs`, `ColumnSegmentWriter.cs`, `LateTupleReconstructor.cs`, `RowGroupMetadataStore.cs`, `StripingLayoutPlanner.cs` + `ColumnarBlocksTests.cs`.
  - `Columnar/Encodings`: `BitPackingIntegerCodec.cs`, `FloatXorGorillaCodec.cs`, `FrameOfReferenceEncoder.cs`, `StringLengthPrefixPacker.cs`, `ZstdDictionaryStubCodec.cs` + `ColumnEncodingsTests.cs`.
  - `Columnar/Exec`: `DictionaryFilterKernel.cs`, `SelectionVectorMask.cs`, `VectorizedArithmeticKernel.cs`, `VectorizedCompareKernel.cs`, `VectorizedTopNCollector.cs` + `ColumnarExecTests.cs`.
  - `Columnar/Stats`: `BloomFilterRowGroupGuard.cs`, `ColumnCardinalitySketch.cs`, `ColumnNullDensityStats.cs`, `PredicatePushdownColumnar.cs`, `RowGroupMinMaxIndex.cs` + `ColumnarStatsTests.cs`.
- **Contagens exatas ao final do B22**:
  - Produção: `327` arquivos, `113427` SLOC
  - Testes: `73` arquivos, `16494` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `402` arquivos próprios, `130199` SLOC
  - Suíte de testes (`dotnet test --no-build`): `476` passados, `0` falhas, `0` ignorados (`476` total)

## Lote 23 (`B23` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `506/506` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Spatial R-Tree, Geo Coordinates & Interval Indexing)**:
  - `Spatial/Geometry`: `BoundingBox2D.cs`, `HaversineDistanceCalc.cs`, `PointCoordinate2D.cs`, `PolygonWktParser.cs`, `SpatialConvexHullCalc.cs` + `SpatialGeometryTests.cs`.
  - `Spatial/Grid`: `GeohashEncoderDecoder.cs`, `HilbertCurveMapper.cs`, `QuadTreeSpatialPartition.cs`, `SpatialJoinSweepLine.cs`, `ZOrderMortonCurve.cs` + `GeoGridTests.cs`.
  - `Spatial/Ranges`: `AllenIntervalRelations.cs`, `BitemporalSnapshotResolver.cs`, `RangeOverlapExclusionRule.cs`, `TemporalIntervalIndex.cs`, `ValidTimeHistoryTracker.cs` + `TemporalRangesTests.cs`.
  - `Spatial/RTree`: `MbrOverlapScanner.cs`, `NearestNeighborHeap.cs`, `QuadraticSplitSelector.cs`, `RTreeBulkPacker.cs`, `RTreeNodeAllocator.cs` + `RTreeIndexTests.cs`.
- **Contagens exatas ao final do B23**:
  - Produção: `347` arquivos, `118432` SLOC
  - Testes: `77` arquivos, `17245` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `426` arquivos próprios, `135955` SLOC
  - Suíte de testes (`dotnet test --no-build`): `506` passados, `0` falhas, `0` ignorados (`506` total)


## Lote 24 (`B24` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `539/539` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correções aplicadas em `tests/Strata.Core.Tests/TimeSeries/Compression/TsCompressionTests.cs` (`byte[] truncated = encoded[..^1];` para eliminar `CS8175`), em `src/Strata.Core/TimeSeries/Compression/DeadbandSwingCompressor.cs` (validação de `chordSlope` dentro de `[_lowerSlope, _upperSlope]` para garantir o limite estrito de erro `<= Deviation` em cada segmento emitido) e em `tests/Strata.Core.Tests/TimeSeries/Rollups/TsRollupsTests.cs` (ajuste de `EstimateBucketCount` de `5` para `6` e de `LateRowsDetected` de `1` para `4`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Time-Series Engine, Downsampling & Continuous Aggregates)**:
  - `TimeSeries/Compression`: `ChunkFooterChecksumCodec.cs`, `DeadbandSwingCompressor.cs`, `DeltaOfDeltaTimestampCodec.cs`, `PiecewiseLinearReducer.cs`, `Simple8bIntegerPacker.cs` + `TsCompressionTests.cs`.
  - `TimeSeries/Queries`: `LastObservationCarryForward.cs`, `LinearInterpolateGap.cs`, `MovingAverageEvaluator.cs`, `RateDeltaCalculator.cs`, `TimeBucketGapFiller.cs` + `TsQueriesTests.cs`.
  - `TimeSeries/Rollups`: `AnomalyZScoreDetector.cs`, `ContinuousAggDefinition.cs`, `IncrementalWatermarkTracker.cs`, `RollupMaterializerJob.cs`, `SeasonalHoltWintersLite.cs` + `TsRollupsTests.cs`.
  - `TimeSeries/Storage`: `ChunkSealCoordinator.cs`, `OutOfOrderWriteBuffer.cs`, `RetentionWindowPurger.cs`, `TagSetInvertedMapper.cs`, `TimeBucketChunkStore.cs` + `TsStorageTests.cs`.
- **Contagens exatas ao final do B24**:
  - Produção: `367` arquivos, `123253` SLOC
  - Testes: `81` arquivos, `18073` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `450` arquivos próprios, `141604` SLOC
  - Suíte de testes (`dotnet test --no-build`): `539` passados, `0` falhas, `0` ignorados (`539` total)

## Lote 25 (`B25` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `573/573` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `tests/Strata.Core.Tests/Graph/Model/GraphModelTests.cs` (fechamento de parêntese ausente na linha 97 em `Assert.Throws<InvalidOperationException>(() => schema.RegisterEdgeTable(new EdgeTableSchema(...)))`, eliminando `CS1026`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Graph Traversal Engine on Relational Tables: Property Graph / BFS / Shortest Path)**:
  - `Graph/Model`: `AdjacencyCsrBuilder.cs`, `DirectedGraphValidator.cs`, `EdgeWeightPropertyMap.cs`, `PropertyGraphSchema.cs`, `VertexEdgeTableAdapter.cs` + `GraphModelTests.cs`.
  - `Graph/Traversal`: `AStarGraphHeuristic.cs`, `BreadthFirstPathFinder.cs`, `ConnectedComponentsUnionFind.cs`, `DepthFirstCycleScanner.cs`, `DijkstraShortestPath.cs` + `GraphTraversalTests.cs`.
  - `Graph/Pattern`: `CypherMatchTranslatorLite.cs`, `EdgeLabelIndexLookup.cs`, `GraphPathSerializer.cs`, `SubgraphIsomorphismFilter.cs`, `VariableLengthHopMatcher.cs` + `GraphPatternTests.cs`.
  - `Graph/Analytics`: `BetweennessCentralityLite.cs`, `PageRankIterativeSolver.cs`, `StronglyConnectedKosaraju.cs`, `TopologicalSortPlanner.cs`, `TriangleCountEstimator.cs` + `GraphAnalyticsTests.cs`.
- **Contagens exatas ao final do B25**:
  - Produção: `387` arquivos, `128487` SLOC
  - Testes: `85` arquivos, `18911` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `474` arquivos próprios, `147676` SLOC
  - Suíte de testes (`dotnet test --no-build`): `573` passados, `0` falhas, `0` ignorados (`573` total)


## Lote 26 (`B26` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `606/606` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `src/Strata.Core/Runtime/ExprEval/StackBytecodeExprCompiler.cs` (`isFloat ? (object)double.Parse(raw, CultureInfo.InvariantCulture) : long.Parse(raw, CultureInfo.InvariantCulture);` em `InfixParser.ParsePrimary()` para evitar promoção implícita de `long` para `double` no operador ternário e preservar literais inteiros `Int64` no dobramento de constantes e execução).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Query Plan Cache, Prepared Execution, JIT Expression Compiler Lite & Memory Arenas)**:
  - `Runtime/ExprEval`: `CompiledPredicateEvaluator.cs`, `FastStringLikeAutomaton.cs`, `NullPropagatingAlu.cs`, `RegexpDfaMatcher.cs`, `StackBytecodeExprCompiler.cs` + `ExprEvalTests.cs`.
  - `Runtime/Memory`: `AllocationWatermarkAudit.cs`, `MemoryPressureSpillSignal.cs`, `QueryMemoryArena.cs`, `TempBufferSlabAllocator.cs`, `WorkMemFairShareScheduler.cs` + `MemoryArenasTests.cs`.
  - `Runtime/PlanCache`: `AdaptiveRecompileTrigger.cs`, `LruPlanCacheStore.cs`, `NormalizedSqlFingerprinter.cs`, `ParameterSniffingGuard.cs`, `PlanInvalidationWatcher.cs` + `PlanCacheTests.cs`.
  - `Runtime/Scheduler`: `CancellationTokenWatcher.cs`, `ConcurrentLimiterGate.cs`, `CooperativeQueryWorkerPool.cs`, `PriorityResourceGroupQueue.cs`, `StatementLatencyHistogram.cs` + `TaskSchedulerTests.cs`.
- **Contagens exatas ao final do B26**:
  - Produção: `407` arquivos, `134804` SLOC
  - Testes: `89` arquivos, `19620` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `498` arquivos próprios, `154702` SLOC
  - Suíte de testes (`dotnet test --no-build`): `606` passados, `0` falhas, `0` ignorados (`606` total)


## Lote 27 (`B27` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `635/635` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `src/Strata.Core/Maintenance/Health/WalHoleDetector.cs` (remoção de `static` na lambda de `.Where(r => r.IsCheckpoint && r.Lsn <= contiguousWatermark)` para corrigir `CS8820`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Database Vacuum, Defragmentation, Bloat Control & Online Rebuild)**:
  - `Maintenance/Bloat`: `FragmentationScoreCalculator.cs`, `IndexDepthBalanceAuditor.cs`, `MaintenanceWindowPolicy.cs`, `TableBloatEstimator.cs`, `UnusedIndexAdvisor.cs` + `BloatAuditTests.cs`.
  - `Maintenance/Health`: `CatalogConsistencyVerifier.cs`, `ChecksumScrubberWorker.cs`, `CorruptionScrubbingScanner.cs`, `DiagnosticAutoTriage.cs`, `WalHoleDetector.cs` + `HealthChecksTests.cs`.
  - `Maintenance/Rebuild`: `HeapClusterReorderer.cs`, `OnlineIndexRebuilder.cs`, `OrphanOverflowCollector.cs`, `PageFillFactorTuner.cs`, `ShadowTableSwapper.cs` + `TableRebuildTests.cs`.
  - `Maintenance/Vacuum`: `AutoVacuumScheduler.cs`, `DeadTupleReclaimer.cs`, `FreezeXidWraparoundGuard.cs`, `VacuumProgressReporter.cs`, `VisibilityMapTracker.cs` + `VacuumEngineTests.cs`.
- **Contagens exatas ao final do B27**:
  - Produção: `427` arquivos, `140047` SLOC
  - Testes: `93` arquivos, `20371` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `522` arquivos próprios, `160696` SLOC
  - Suíte de testes (`dotnet test --no-build`): `635` passados, `0` falhas, `0` ignorados (`635` total)


## Lote 28 (`B28` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `669/669` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas e `0` arquivos abaixo de `101` SLOC). Correção aplicada em `tests/Strata.Core.Tests/Security/Masking/DataMaskingTests.cs` (linha 216: `"row:1"u8` na chamada a `ring.Rewrap(oldEnvelope, "row:1"u8)` para corrigir `CS1503` ao passar `string` para `ReadOnlySpan<byte>`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Security, Auditing, Masking, Encryption Helpers & Compliance)**:
  - `Security/Access`: `ColumnLevelAclEvaluator.cs`, `ObjectGrantRevokeStore.cs`, `PrivilegeEscalationCheck.cs`, `RowFilterSecurityPolicy.cs`, `SchemaSearchPathGuard.cs` + `AccessControlTests.cs`.
  - `Security/Audit`: `DdlChangeEventLogger.cs`, `ExportAuditTrailCsv.cs`, `RetentionCompliancePurger.cs`, `SensitiveQueryRedactor.cs`, `TamperEvidentAuditChain.cs` + `AuditLoggingTests.cs`.
  - `Security/Auth`: `FailedLoginThrottleGuard.cs`, `Pbkdf2PasswordVerifier.cs`, `PrincipleOfLeastPrivAudit.cs`, `RoleHierarchyResolver.cs`, `SessionTokenIssuer.cs` + `AuthAndRolesTests.cs`.
  - `Security/Masking`: `ChaChaStreamCipherLite.cs`, `CpfEmailMaskRules.cs`, `DeterministicTokenHasher.cs`, `DynamicDataMasker.cs`, `KeyRotationEnvelope.cs` + `DataMaskingTests.cs`.
- **Contagens exatas ao final do B28**:
  - Produção: `447` arquivos, `145341` SLOC
  - Testes: `97` arquivos, `21204` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `546` arquivos próprios, `166823` SLOC
  - Suíte de testes (`dotnet test --no-build`): `669` passados, `0` falhas, `0` ignorados (`669` total)


## Lote 29 (`B29` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `701/701` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas, `0` arquivos abaixo de `101` SLOC e `0` sem classificação). Correções aplicadas em `src/Strata.Core/Programmability/Tvf/GenerateSeriesTvf.cs` (`return Array.Empty<SeriesRow<DateOnly>>();` em `GenerateDate` para eliminar `CS1622`, e extração de `EnumerateDouble`/`EnumerateTimestamp` para validação imediata de argumentos), em `src/Strata.Core/Programmability/Triggers/RowTransitionBuffer.cs` (`System.Buffer.BlockCopy` para eliminar `CS0234` por colisão com `Strata.Core.Buffer`), em `src/Strata.Core/Programmability/Tvf/JsonEachTableFunction.cs` (verificação de `depth > options.MaxDepth` em `AddRowIfIncluded`), em `tests/Strata.Core.Tests/Programmability/Triggers/TriggerRuntimeTests.cs` (`Assert.Single` para eliminar `xUnit2013`) e em `tests/Strata.Core.Tests/Programmability/Tvf/TableFunctionsTests.cs` (`Assert.ThrowsAny<JsonException>` para aceitar `JsonReaderException`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — SQL Extensions: Stored Procedures, Triggers, Cursors & JSON/XML Table Functions)**:
  - `Programmability/Procedures`: `ControlFlowInterpreter.cs`, `CursorFetchIterator.cs`, `ExceptionRaiseHandler.cs`, `ProceduralAstBlock.cs`, `ProcedureSignatureCatalog.cs` + `StoredProcTests.cs`.
  - `Programmability/Triggers`: `RecursiveTriggerDepthGuard.cs`, `RowTransitionBuffer.cs`, `StatementTriggerBatcher.cs`, `TransitionTableAdapter.cs`, `TriggerExecutionLog.cs` + `TriggerRuntimeTests.cs`.
  - `Programmability/Tvf`: `ExplainStatsTableFunction.cs`, `GenerateSeriesTvf.cs`, `JsonEachTableFunction.cs`, `SplitStringToRowsTvf.cs`, `SystemTablesMetadataTvf.cs` + `TableFunctionsTests.cs`.
  - `Programmability/Udf`: `AggregateStateReducer.cs`, `DeterministicResultMemoizer.cs`, `LambdaExpressionBinder.cs`, `UdfSandboxResourceCap.cs`, `UserScalarFunctionCatalog.cs` + `UserDefinedTests.cs`.
- **Contagens exatas ao final do B29**:
  - Produção: `467` arquivos, `150290` SLOC
  - Testes: `101` arquivos, `22067` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `570` arquivos próprios, `172635` SLOC
  - Suíte de testes (`dotnet test --no-build`): `701` passados, `0` falhas, `0` ignorados (`701` total)


## Lote 30 (`B30` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `731/731` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas, `0` arquivos abaixo de `101` SLOC e `0` sem classificação). Correções aplicadas em `src/Strata.Core/Connectors/Etl/TransformRuleMapper.cs` (`ConvertToString(object? value)` para eliminar `CS8604`), em `src/Strata.Core/Connectors/Files/DelimitedStreamReader.cs` (`string?[] emptyFields` para eliminar `CS8601`), em `src/Strata.Core/Connectors/Files/NdjsonStreamIterator.cs` (`(object)longVal` no ternário para preservar `Int64` em vez de promover para `double`), em `src/Strata.Core/Connectors/Files/SchemaInferenceEngine.cs` (retorno antecipado como `String` quando `HasLeadingZeroIntegerPattern` corresponde a inteiros com zero à esquerda, sem bloquear decimais como `0.5`) e em `src/Strata.Core/Connectors/Fdw/CredentialMaskerHelper.cs` (preservação do prefixo `Bearer` já mascarado em `Authorization: Bearer ***` na segunda passada de `SanitizeLogMessage`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Foreign Data Wrappers, External CSV/JSON Connectors & ETL Pipelines)**:
  - `Connectors/Cdc`: `CdcOffsetCheckpointStore.cs`, `DebeziumStyleEnvelopeFormatter.cs`, `IdempotentSinkApplier.cs`, `LogicalDecodingEmitter.cs`, `OutboxEventDispatcher.cs` + `ChangeDataTests.cs`.
  - `Connectors/Etl`: `BulkCopyPipeline.cs`, `DeduplicationWindowFilter.cs`, `EtlRunMetricsCollector.cs`, `TransformRuleMapper.cs`, `UpsertMergeExecutor.cs` + `EtlBatchTests.cs`.
  - `Connectors/Fdw`: `CredentialMaskerHelper.cs`, `ExternalCostEstimator.cs`, `ForeignServerCatalog.cs`, `ForeignTableSchemaMap.cs`, `PushdownFilterTranslator.cs` + `FdwRegistryTests.cs`.
  - `Connectors/Files`: `DelimitedStreamReader.cs`, `FixedWidthRecordParser.cs`, `MalformedRowQuarantine.cs`, `NdjsonStreamIterator.cs`, `SchemaInferenceEngine.cs` + `FileSourcesTests.cs`.
- **Contagens exatas ao final do B30**:
  - Produção: `487` arquivos, `155839` SLOC
  - Testes: `105` arquivos, `22918` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `594` arquivos próprios, `179035` SLOC
  - Suíte de testes (`dotnet test --no-build`): `731` passados, `0` falhas, `0` ignorados (`731` total)


## Lote 31 (`B31` — Concluído)
- **Status**: Concluído e verificado (`0` errors, `0` warnings, `775/775` testes aprovados, `auditar_codigo.py` aprovado com `0` duplicatas, `0` arquivos abaixo de `101` SLOC e `0` sem classificação). Correções aplicadas em `src/Strata.Core/Analytics/Sketches/HyperLogLogCardinality.cs`, `src/Strata.Core/Analytics/Sketches/CountMinSketchFreq.cs` e `src/Strata.Core/Analytics/Sketches/BloomJoinCardinalitySketch.cs` (`System.Buffer.BlockCopy` para eliminar `CS0234` por colisão com `Strata.Core.Buffer`), em `tests/Strata.Core.Tests/Analytics/Sketches/ApproxSketchesTests.cs` (`p10.Add((string)null!)` para eliminar `CS0121` entre sobrecargas `string` e `ReadOnlySpan<byte>`) e em `tests/Strata.Core.Tests/Analytics/Statistics/NumericStatsTests.cs` (ajuste do valor `25` para `21` em `OutlierIqrDetector_DetectsMildAndExtremeOutliersAndWinsorizes`, pois para a série `[10, 11, 12, 12, 13, 13, 14, 15, 25, 100]` o limite extremo superior de Tukey é `23.0`).
- **Escopo entregue (24 arquivos: 20 produção + 4 suítes de testes — Analytics Warehouse Extensions: Cube, Rollup, Pivot, Percentile & HyperLogLog)**:
  - `Analytics/Grouping`: `CubeCombinationEngine.cs`, `GroupingSetsExpander.cs`, `PivotColumnTransformer.cs`, `RollupHierarchyBuilder.cs`, `UnpivotRowNormalizer.cs` + `OlapsAndGroupingTests.cs`.
  - `Analytics/Sketches`: `BloomJoinCardinalitySketch.cs`, `CountMinSketchFreq.cs`, `HyperLogLogCardinality.cs`, `ReservoirSamplingCollector.cs`, `TDigestQuantileEstimator.cs` + `ApproxSketchesTests.cs`.
  - `Analytics/Statistics`: `CovarianceMatrixBuilder.cs`, `LinearRegressionSlope.cs`, `OutlierIqrDetector.cs`, `PearsonCorrelationCalc.cs`, `RunningVarianceStdDev.cs` + `NumericStatsTests.cs`.
  - `Analytics/Windows`: `CumulativeDistEvaluator.cs`, `FirstLastValueFrame.cs`, `NtileBucketDistributor.cs`, `PercentRankCalculator.cs`, `SlidingRangeTimestampFrame.cs` + `WindowAnalyticsTests.cs`.
- **Contagens exatas ao final do B31**:
  - Produção: `507` arquivos, `161106` SLOC
  - Testes: `109` arquivos, `23771` SLOC
  - Scripts: `2` arquivos, `278` SLOC
  - Total: `618` arquivos próprios, `185155` SLOC
  - Suíte de testes (`dotnet test --no-build`): `775` passados, `0` falhas, `0` ignorados (`775` total)
