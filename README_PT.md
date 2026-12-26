<div align="center">

**🌐 Choose Language / Selecione o Idioma / Elija el Idioma**

[![🇺🇸 English](https://img.shields.io/badge/🇺🇸%20English-README.md-005CA5?style=for-the-badge)](README.md)&nbsp;&nbsp;&nbsp;[![🇧🇷 Português](https://img.shields.io/badge/🇧🇷%20Português-Atual-009C3B?style=for-the-badge)](README_PT.md)&nbsp;&nbsp;&nbsp;[![🇪🇸 Español](https://img.shields.io/badge/🇪🇸%20Español-README__ES.md-C60B1E?style=for-the-badge)](README_ES.md)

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
              Banco de Dados Relacional Embarcado com Árvores B+, WAL e Planejador SQL
```

---

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet)
![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=for-the-badge&logo=csharp)
![xUnit](https://img.shields.io/badge/xUnit-2.9.3-FF6D00?style=for-the-badge)
![Python](https://img.shields.io/badge/Python-3.14-3776AB?style=for-the-badge&logo=python)
![PowerShell](https://img.shields.io/badge/PowerShell-5.1-012456?style=for-the-badge&logo=powershell)
![Platform](https://img.shields.io/badge/Windows-Native-0078D6?style=for-the-badge&logo=windows)

<br/>

> **Um banco de dados relacional embarcado autocontido em C# 14 / .NET 10 sem dependências externas em tempo de execução.**
> Inclui páginas de 4 KB com slots, índices B+, recuperação WAL após falhas, bloqueios MVCC/2PL, parser SQL, inspetor de planos e console em português.

<br/>

![Arquivos Próprios](https://img.shields.io/badge/Arquivos%20Próprios-66-blue?style=flat-square)
![Linhas Efetivas](https://img.shields.io/badge/SLOC%20Efetivo-8.600%2B-green?style=flat-square)
![Testes](https://img.shields.io/badge/Testes-62%2F62%20Aprovados-brightgreen?style=flat-square)
![Avisos](https://img.shields.io/badge/Avisos%20Compilação-0-success?style=flat-square)
![Duplicatas](https://img.shields.io/badge/Duplicatas-0-brightgreen?style=flat-square)

</div>

---

## 📑 Índice

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

<table>
<tr>
<td valign="top" width="50%">

**🏗️ Sistema**
- [🌟 Visão Geral](#-visão-geral)
- [🏗️ Arquitetura do Sistema](#️-arquitetura-do-sistema)
- [🛠️ Stack Tecnológica](#️-stack-tecnológica)
- [🎨 Padrões de Projeto Aplicados](#-padrões-de-projeto-aplicados)
- [📁 Estrutura do Projeto](#-estrutura-do-projeto)

**📦 Módulos**
- [📦 Módulos do Sistema](#-módulos-do-sistema)

</td>
<td valign="top" width="50%">

**💼 Negócio**
- [💼 Regras de Negócio](#-regras-de-negócio)
- [✅ Requisitos Funcionais](#-requisitos-funcionais)
- [⚡ Requisitos Não Funcionais](#-requisitos-não-funcionais)

**📐 Design & Operação**
- [🗄️ Modelo de Dados](#️-modelo-de-dados)
- [🔄 Fluxos do Sistema](#-fluxos-do-sistema)
- [🔐 Segurança](#-segurança)
- [🚀 Instalação & Execução](#-instalação--execução)
- [🧪 Testes Automatizados](#-testes-automatizados)
- [📊 Métricas & Monitoramento](#-métricas--monitoramento)
- [⚠️ Limitações Conhecidas](#️-limitações-conhecidas)

</td>
</tr>
</table>

---

</details>

## 🌟 Visão Geral

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

O `strata-sql` é um sistema gerenciador de banco de dados relacional embarcado projetado para armazenar tabelas de forma durável em arquivos paginados (`.strata`), protegidos por um log de gravação antecipada binário (`.wal`) e indexados por arquivos de árvore B+ em disco (`.idx`). Como `rustc` e `cargo` não estão disponíveis no ambiente Windows, a implementação foi adaptada de forma limpa para **.NET 10 (C# 14)** com `TreatWarningsAsErrors=true` e `Nullable=enable`, mantendo zero dependências de terceiros nos assemblies de produção.

Os usuários podem incorporar o motor diretamente via API C# (`StrataDatabase`, `SqlExecutor`, `TransactionManager`) ou operar pela CLI e console interativo em português do Brasil (`strata-sql`), inspecionando planos físicos com `EXPLAIN`, comparando busca indexada contra varredura sequencial em 10.000 linhas, validando recuperação após falha antes e depois de `COMMIT` e executando backups consistentes com manifesto SHA-256.

### 🎯 Objetivos do Sistema

| Objetivo | Descrição |
|---|---|
| 🧱 **Armazenamento Paginado** | Persistir esquemas e linhas variáveis em páginas fixas de 4.096 bytes com checksum FNV-1a (`PageManager`, `SlottedPage`). |
| 📓 **Recuperação ACID** | Garantir atomicidade e durabilidade via `WriteAheadLog`, `CheckpointManager`, `SavepointCoordinator` e replay Redo/Undo. |
| 🌲 **Buscas Indexadas Rápidas** | Manter árvores B+ persistentes de ordem 32 (`BPlusTreeIndex`), índice secundário de texto e codificador de chaves compostas. |
| 🔍 **Motor SQL Relacional** | Tokenizar, analisar, otimizar e executar `CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE`, `JOIN`, `GROUP BY`, subconsultas e `EXPLAIN`. |
| 📊 **Otimizador por Custos** | Coletar histogramas equi-largura (`StatisticsCollector`), dobrar constantes e comparar planos físicos (`QueryPlanDiffTool`). |
| 🔒 **Controle de Concorrência** | Oferecer bloqueios em duas fases com detecção de deadlocks (`LockManager`) e cadeias MVCC (`MvccVersionChain`). |
| 💾 **Backup Consistente** | Gravar cópias atômicas do banco e WAL validadas por manifestos SHA-256 (`ConsistentBackupManager`). |
| 💬 **CLI e REPL em Português** | Entregar console interativo, ajuda contextual, sugestões de erro por distância de edição e códigos de saída padronizados. |

---

</details>

## 🏗️ Arquitetura do Sistema

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Diagrama de Módulos

```mermaid
flowchart TB
    subgraph CLI["Camada Console & CLI (Strata.Cli)"]
        P["Program.cs\nDespachante CLI"]
        REPL["SqlConsoleRepl\nShell Interativo PT-BR"]
        SH["ReplShortcutHandler\nAtalhos & Exportação"]
    end

    subgraph SQL["Camada SQL & Otimizador (Strata.Core)"]
        LEX["SqlLexer & SqlParser\nLéxico & AST Recursiva"]
        OPT["QueryPlanner\nStatisticsCollector & PlanDiff"]
        EXE["SqlExecutor & Volcano\nExternalMergeSort & HashAgg"]
    end

    subgraph TX["Concorrência & Durabilidade (Strata.Core)"]
        TM["TransactionManager\nSavepoints & Redo/Undo"]
        WAL["WriteAheadLog\nCheckpointManager & Compactor"]
        CC["LockManager (2PL)\nMvccVersionChain"]
    end

    subgraph STOR["Armazenamento & Índices (Strata.Core)"]
        BP["BufferPoolManager\nClockReplacer & Telemetria"]
        PM["PageManager & SlottedPage\nFSM, Overflow & Compactador"]
        BT["BPlusTreeIndex\nSecondaryIndex & Integridade"]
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

### Camadas Arquiteturais

```mermaid
flowchart LR
    L1["CLI & REPL PT-BR\nStrata.Cli"] --> L2["Parser SQL & Planejador\nStrata.Core.Sql / Optimizer"]
    L2 --> L3["Execução Volcano & Restrições\nStrata.Core.Execution / Constraints"]
    L3 --> L4["WAL, Bloqueios 2PL, MVCC & Buffer\nStrata.Core.Wal / Transactions / Buffer"]
    L4 --> L5["Páginas 4 KB & Árvores B+\nStrata.Core.Storage / Index"]

    style L1 fill:#1565C0,color:#fff
    style L2 fill:#2E7D32,color:#fff
    style L3 fill:#6A1B9A,color:#fff
    style L4 fill:#BF360C,color:#fff
    style L5 fill:#1e3a5f,color:#fff
```

---

</details>

## 🛠️ Stack Tecnológica

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

<table>
<thead>
<tr>
<th>Camada</th>
<th>Tecnologia</th>
<th>Versão</th>
<th>Finalidade</th>
</tr>
</thead>
<tbody>
<tr>
<td rowspan="2">Núcleo de Execução</td>
<td>.NET SDK</td>
<td>10.0</td>
<td>Runtime gerenciado, E/S com Span/BinaryPrimitives e execução JIT</td>
</tr>
<tr>
<td>Linguagem C#</td>
<td>14.0</td>
<td>Linguagem base com <code>Nullable=enable</code> e <code>TreatWarningsAsErrors=true</code></td>
</tr>
<tr>
<td rowspan="2">Testes</td>
<td>xUnit</td>
<td>2.9.3</td>
<td>Suítes unitárias, integração, crash recovery e ponta a ponta de 10.000 linhas</td>
</tr>
<tr>
<td>Microsoft.NET.Test.Sdk</td>
<td>18.8.1</td>
<td>Hospedeiro de execução com <code>xunit.runner.visualstudio</code> 3.1.4</td>
</tr>
<tr>
<td rowspan="2">Ferramental & Auditoria</td>
<td>Python</td>
<td>3.14</td>
<td>Auditor léxico de SLOC e duplicatas (<code>scripts/auditar_codigo.py</code>)</td>
</tr>
<tr>
<td>Windows PowerShell</td>
<td>5.1</td>
<td>Compilação reproduzível, validação CLI E2E e demonstração (<code>scripts/demonstrar_strata.ps1</code>)</td>
</tr>
</tbody>
</table>

---

</details>

## 🎨 Padrões de Projeto Aplicados

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

| Padrão | Onde | Justificativa |
|---|---|---|
| **Iterador Volcano** | `src/Strata.Core/Execution/VolcanoOperators.cs` | Transmite tuplas por demanda (`Open`/`TryNext`/`Close`) entre varredura, filtro e limite |
| **Write-Ahead Logging** | `src/Strata.Core/Wal/WriteAheadLog.cs` | Persiste quadros com checksum FNV-1a antes de alterar páginas de dados |
| **2PL + Grafo de Espera** | `src/Strata.Core/Transactions/LockManager.cs` | Gerencia bloqueios `Shared`/`Exclusive` e detecta ciclos por DFS |
| **Cadeia MVCC** | `src/Strata.Core/Transactions/MvccVersionChain.cs` | Controla visibilidade por snapshot (`Xmin`/`Xmax`) sem bloquear leitores |
| **Clock / Segunda Chance** | `src/Strata.Core/Buffer/ClockReplacer.cs` | Seleciona frames vítimas no Buffer Pool em tempo O(1) amortizado |
| **Planejador por Custos** | `src/Strata.Core/Optimizer/QueryPlanner.cs` | Escolhe `IndexSeekPlan` vs `SeqScanPlan` com base em `TableStatistics` |
| **Slotted Page** | `src/Strata.Core/Storage/SlottedPage.cs` | Aloca registros variáveis do fim ao início da página com diretório de slots |
| **Gravação Atômica Temp** | `src/Strata.Core/Storage/ConsistentBackupManager.cs` | Escreve arquivos temporários e manifestos SHA-256 antes da troca atômica |

---

</details>

## 📁 Estrutura do Projeto

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

```text
strata-sql/                                    # Raiz do repositório
├── 📂 src/
│   ├── 📂 Strata.Core/                        # Biblioteca núcleo do banco relacional
│   │   ├── 📂 Buffer/                         # BufferPoolManager, ClockReplacer, BufferPoolTelemetry
│   │   ├── 📂 Catalog/                        # SchemaCatalog, TableSchema, ColumnDefinition
│   │   ├── 📂 Constraints/                    # ConstraintValidator (PK, UNIQUE, NOT NULL, CHECK)
│   │   ├── 📂 Engine/                         # StrataDatabase e valores DbValue
│   │   ├── 📂 Execution/                      # VolcanoOperators, ExternalMergeSorter, SortMergeJoinOperator, HashAggregateOperator
│   │   ├── 📂 Index/                          # BPlusTreeIndex, BPlusTreeIntegrityVerifier, RangeScanCursor, SecondaryStringIndex, CompositeKeyEncoder
│   │   ├── 📂 Optimizer/                      # QueryPlanner, StatisticsCollector, LogicalOptimizerPasses, JoinOrderCostEstimator, QueryPlanDiffTool
│   │   ├── 📂 Sql/                            # SqlLexer, SqlAst, SqlParser, SqlExecutor, SqlResultFormatter, SqlBatchScriptRunner, SqlDiagnosticSuggester
│   │   ├── 📂 Storage/                        # PageManager, SlottedPage, FreeSpaceMap, SlottedPageCompactor, OverflowPageChain, PageHexInspector, ConsistentBackupManager, DatabaseIntegrityChecker, PageCacheWarmer
│   │   ├── 📂 Transactions/                   # TransactionManager, LockManager, MvccVersionChain, SavepointCoordinator
│   │   └── 📂 Wal/                            # WriteAheadLog, CheckpointManager, WalInspector, WalCompactor
│   └── 📂 Strata.Cli/                         # Interface de terminal e REPL em PT-BR
│       ├── 📄 Program.cs                      # Subcomandos CLI (demo-lote1, demo-aceite, executar-sql, backup, restaurar, inspecionar)
│       ├── 📄 SqlConsoleRepl.cs               # Console SQL interativo com ajuda contextual
│       └── 📄 ReplShortcutHandler.cs          # Atalhos (.atalhos, .estatisticas, .exportar-csv)
├── 📂 tests/
│   └── 📂 Strata.Core.Tests/                  # 17 suítes xUnit (Lotes 1–8) cobrindo testes unitários, integração e ponta a ponta
├── 📂 scripts/
│   ├── 📄 auditar_codigo.py                   # Auditor léxico de SLOC, duplicatas e inventário CSV
│   └── 📄 demonstrar_strata.ps1               # Roteiro reproduzível de build, testes, CLI e auditoria
├── 📄 StrataSql.sln                           # Solução .NET 10
├── 📄 PLANO.md                                # Plano arquitetural e matriz de requisitos
├── 📄 PROGRESSO.md                            # Registro cronológico por lotes
├── 📄 ARQUITETURA.md                          # Resumo das camadas
├── 📄 MODULOS.md                              # Índice dos módulos
├── 📄 DECISOES_TECNICAS.md                    # Decisões técnicas e adaptações
├── 📄 PENDENCIAS.md                           # Pendências rumo à escala final
├── 📄 INVENTARIO_ARQUIVOS.csv                 # Inventário CSV gerado pelo auditor
├── 📄 README.md                               # Documentação principal em inglês
├── 📄 README_PT.md                            # Documentação em português do Brasil
└── 📄 README_ES.md                            # Documentação em espanhol
```

---

</details>

## 📦 Módulos do Sistema

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Armazenamento & Páginas (`Strata.Core.Storage`)
Gerencia páginas de 4.096 bytes (`STRT`, cabeçalho v1, checksum FNV-1a), diretórios de slots variáveis, compactação preservando IDs de slot, páginas de overflow encadeadas, mapas de espaço livre e verificação física.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `PageManager` | `OpenOrCreate`, `AllocatePage`, `ReadPage`, `WritePage` | E/S paginada de 4 KB com rejeição de corrupção e versão (`ST0001`–`ST0010`) |
| `SlottedPage` | `TryInsert`, `TryGetRecord`, `DeleteRecord`, `EnumerateLiveRecords` | Armazenamento variável por página de 4 KB |
| `FreeSpaceMap` | `UpdatePage`, `FindPageWithFreeSpace`, `FindCompactionCandidates` | Rastreia ocupação (`Full`..`Empty`) |
| `OverflowPageChain` | `WriteLargePayload`, `ReadLargePayload`, `CountChainPages` | Encadeia páginas extras para valores acima de 4.084 bytes |
| `ConsistentBackupManager` | `CreateBackup`, `VerifyBackup`, `RestoreBackup`, `CleanupOrphanTempFiles` | Backups atômicos com manifesto SHA-256 |
| `DatabaseIntegrityChecker` | `CheckFile`, `FormatReport` | Valida cabeçalho, catálogo, cadeias de páginas e JSON das linhas |

---

### Camada Buffer Pool (`Strata.Core.Buffer`)
Mantém frames em memória RAM com proteção por `PinCount`, controle de páginas sujas, telemetria de acerto e aquecimento de cache na abertura.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `BufferPoolManager` | `FetchPage`, `UnpinPage`, `FlushPage`, `FlushAll` | Cache de capacidade fixa com política LRU |
| `ClockReplacer` | `Pin`, `Unpin`, `RecordAccess`, `TryPickVictim` | Seleção circular de vítimas por Segunda Chance |
| `BufferPoolTelemetry` | `CaptureSnapshot`, `EvaluateHealthWarnings`, `FormatReport` | Taxas de acerto/falha e latências médias em microssegundos |

---

### WAL, Transações & Concorrência (`Strata.Core.Wal` & `Transactions`)
Oferece semântica atômica de `COMMIT`/`ROLLBACK`, tolerância a registros truncados no WAL, savepoints aninhados, compactação de log, bloqueios 2PL e cadeias MVCC.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `WriteAheadLog` | `OpenOrCreate`, `Append`, `ReadAllRecords`, `Truncate` | Log binário sequencial com LSN e checksum FNV-1a |
| `TransactionManager` | `Begin`, `RecordInsert`, `Commit`, `Rollback`, `Recover` | Ciclo transacional e recuperação Redo/Undo após queda |
| `SavepointCoordinator` | `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` | Reversão parcial dentro de transações ativas |
| `LockManager` | `TryAcquire`, `ReleaseAll`, `HasCycleFrom` | Bloqueios Shared/Exclusive com detecção de deadlock (`ST1401`) |
| `MvccVersionChain` | `InsertVersion`, `DeleteLatestVisible`, `ReadVisible`, `VacuumDeadVersions` | Visibilidade por snapshot e coleta de versões mortas |

---

### Indexação & Catálogo (`Strata.Core.Catalog` & `Index`)
Armazena esquemas relacionais e mantém árvores B+ primárias, índices secundários de texto com busca por prefixo e codificação binária composta ordenável.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `SchemaCatalog` | `RegisterTable`, `TryGetTable`, `SaveTo`, `LoadFrom` | Catálogo persistido na página raiz |
| `BPlusTreeIndex` | `Insert`, `TryFind`, `RangeSearch`, `SaveToFile`, `LoadFromFile` | Árvore B+ de ordem configurável com arquivo `.idx` |
| `BPlusTreeIntegrityVerifier` | `Verify`, `AssertValid`, `VerifyPersistenceParity` | Verifica ordem estrita das folhas e paridade de ponteiros |
| `SecondaryStringIndex` | `Add`, `FindExact`, `FindByPrefix`, `FindRange` | Índice ordenado para texto com consulta por prefixo |
| `CompositeKeyEncoder` | `Encode`, `CompareEncoded`, `EncodePrefixBounds` | Codificação big-endian preservando ordem lexicográfica |

---

### SQL, Restrições, Execução & Otimizador (`Strata.Core.Sql`, `Execution`, `Optimizer`)
Analisa comandos SQL, impõe restrições, gera histogramas, otimiza planos e executa fluxos relacionais.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `SqlLexer` & `SqlParser` | `TokenizeAll`, `ParseStatement` | Lexer e parser para DDL/DML/JOIN/GROUP BY/IN/`EXPLAIN` |
| `SqlExecutor` | `ExecuteSql`, `ExecuteStatement` | Execução de DDL, DML, junções, agregações, subconsultas e `EXPLAIN` |
| `VolcanoOperators` | `TableScanOperator`, `FilterOperator`, `ProjectionLimitOperator` | Operadores físicos em fluxo sob demanda |
| `ExternalMergeSorter` & `SortMergeJoinOperator` | `Sort`, `ExecuteEquiJoin`, `ExecuteLeftAntiJoin` | Merge sort externo em K vias e sort-merge join |
| `QueryPlanner` & `StatisticsCollector` | `BuildPlan`, `CollectForTable`, `EstimateRangeSelectivity` | Custo baseado em histogramas e seleção `IndexSeek` |

---

### CLI & Console Interativo (`Strata.Cli`)
Fornece subcomandos em português do Brasil e atalhos REPL com códigos de saída padronizados.

| Componente | APIs Principais | Responsabilidade |
|---|---|---|
| `Program` | `Main`, `Execute` | Despachante CLI (`demo-lote1`, `demo-aceite`, `executar-sql`, `backup`, `restaurar`, `inspecionar`) |
| `SqlConsoleRepl` | `Run`, `RenderResult` | Shell SQL interativo com saída tabular e recuperação de erros |
| `ReplShortcutHandler` | `TryHandleDotCommand`, `PrintShortcuts` | Comandos `.atalhos`, `.estatisticas`, `.exportar-csv`, `.validar` |

---

</details>

## 💼 Regras de Negócio

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Regras de Integridade e Validação de Dados

| # | Regra | Imposição |
|---|---|---|
| RN-01 | Arquivos de banco devem iniciar com `STRT`, `FormatVersion = 1` e checksum FNV-1a válido | Imposto em `PageManager.OpenOrCreate` (`ST0003`–`ST0005`) |
| RN-02 | Colunas `NOT NULL` (`IsNullable = false`) rejeitam `NULL` antes de gravar no disco | Imposto em `StrataDatabase.InsertRow` e `ConstraintValidator` (`ST0202`) |
| RN-03 | Colunas chave primária e `UNIQUE` rejeitam duplicidades na tabela | Imposto em `ConstraintValidator.ValidateInsert` (`ST1003`) |
| RN-04 | Regras `CHECK` registradas rejeitam inteiros fora da condição configurada | Imposto em `ConstraintValidator.ValidateInsert` (`ST1004`) |

### Regras de Durabilidade e Concorrência

| # | Regra | Imposição |
|---|---|---|
| RN-05 | Apenas transações com registro `WalRecordType.Commit` sobrevivem à recuperação pós-falha | Imposto em `TransactionManager.Recover` |
| RN-06 | Registros parciais ou corrompidos na cauda do `.wal` são descartados na reabertura | Imposto em `WriteAheadLog.ReadRecordsFromStream` |
| RN-07 | Ciclos de espera entre detentores de bloqueios `Shared`/`Exclusive` falham como deadlock | Imposto em `LockManager.RegisterWaitAndDetectDeadlock` (`ST1401`) |
| RN-08 | Restaurações de backup verificam o hash SHA-256 antes de sobrescrever o arquivo destino | Imposto em `ConsistentBackupManager.RestoreBackup` (`ST0903`) |

---

</details>

## ✅ Requisitos Funcionais

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

| ID | Requisito | Prioridade | Estado |
|---|---|---|---|
| RF-01 | Alocação de páginas fixas de 4.096 bytes e armazenamento por *slotted pages* | 🔴 Alta | ✅ Implementado |
| RF-02 | Catálogo persistido de tabelas e colunas (`INT`, `TEXT`, `REAL`, `BOOL`) | 🔴 Alta | ✅ Implementado |
| RF-03 | Buffer Pool com substituição LRU, Clock, contagem de pins e telemetria | 🔴 Alta | ✅ Implementado |
| RF-04 | Write-Ahead Log binário com checksum e tolerância a cauda truncada | 🔴 Alta | ✅ Implementado |
| RF-05 | Transações (`BEGIN`, `COMMIT`, `ROLLBACK`), savepoints e recuperação após queda | 🔴 Alta | ✅ Implementado |
| RF-06 | Índice B+ persistente com busca exata e varredura por faixa | 🔴 Alta | ✅ Implementado |
| RF-07 | Comparativo entre busca indexada e varredura sequencial em 10.000 linhas | 🔴 Alta | ✅ Implementado |
| RF-08 | Lexer e parser SQL (`DDL`, `DML`, `JOIN`, `GROUP BY`, subconsulta `IN`) | 🔴 Alta | ✅ Implementado |
| RF-09 | Planejador por custos `QueryPlanner` com inspeção de planos `EXPLAIN` | 🔴 Alta | ✅ Implementado |
| RF-10 | Imposição de restrições `PRIMARY KEY`, `NOT NULL`, `UNIQUE` e `CHECK` | 🔴 Alta | ✅ Implementado |
| RF-11 | Histogramas equi-largura e estimativa de seletividade | 🟡 Média | ✅ Implementado |
| RF-12 | Operadores Volcano, external merge sort, sort-merge join e agregação por hash | 🟡 Média | ✅ Implementado |
| RF-13 | Bloqueios em duas fases com detecção de deadlocks e cadeias MVCC | 🟡 Média | ✅ Implementado |
| RF-14 | Backup consistente atômico e restauração validada por SHA-256 | 🔴 Alta | ✅ Implementado |
| RF-15 | CLI e REPL em português do Brasil com atalhos e códigos de saída padronizados | 🟡 Média | ✅ Implementado |
| RF-16 | Auditor léxico reproduzível de SLOC e duplicatas (`scripts/auditar_codigo.py`) | 🔴 Alta | ✅ Implementado |
| RF-17 | Meta obrigatória de escala (`>= 1.001` arquivos próprios `>= 101` SLOC cada) | 🔴 Alta | ⚠️ Parcial |

---

</details>

## ⚡ Requisitos Não Funcionais

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

| ID | Categoria | Requisito | Meta |
|---|---|---|---|
| RNF-01 | ⚡ Desempenho | Busca B+ em 10.000 linhas visita O(log N) nós da árvore | Verificado <= 5 nós visitados |
| RNF-02 | 🛡️ Confiabilidade | Reabertura preserva somente transações confirmadas após falha | Verificado em `Batch2`, `Batch7`, `demo-aceite` |
| RNF-03 | 💾 Durabilidade | Interrupções em gravação/backup jamais corrompem o original | Escrita temporária atômica + SHA-256 |
| RNF-04 | 🔍 Manutenibilidade | Zero avisos do compilador em toda a solução | `TreatWarningsAsErrors=true` (0 avisos) |
| RNF-05 | 📏 Qualidade de Código | Zero arquivos duplicados e zero arquivos abaixo de 101 SLOC | Verificado por `auditar_codigo.py` (`0` duplicatas, `0` < 101) |
| RNF-06 | 🌐 Usabilidade | Mensagens, ajuda contextual e sugestões em português do Brasil | Saída UTF-8 + `SqlDiagnosticSuggester` |
| RNF-07 | 🔒 Isolamento | Isolamento por snapshot e detecção de ciclos entre transações | `MvccVersionChain` + `LockManager` |
| RNF-08 | 🧪 Testabilidade | Suíte xUnit determinística executável sem rede | 62/62 aprovados via `dotnet test` |

---

</details>

## 🗄️ Modelo de Dados

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Diagrama Entidade-Relacionamento

```mermaid
erDiagram
    DATABASE_HEADER ||--|| SCHEMA_CATALOG : "aponta via CatalogRootPage"
    SCHEMA_CATALOG ||--o{ TABLE_SCHEMA : contem
    TABLE_SCHEMA ||--|{ COLUMN_DEFINITION : define
    TABLE_SCHEMA ||--|{ SLOTTED_PAGE : "paginas encadeadas"
    SLOTTED_PAGE ||--o{ DB_ROW : armazena
    TABLE_SCHEMA ||--o| BPLUS_TREE_INDEX : "indice chave primaria"
    WRITE_AHEAD_LOG ||--o{ WAL_RECORD : anexa
    BACKUP_MANIFEST }o--|| DATABASE_HEADER : "verifica SHA-256"

    DATABASE_HEADER {
        string Magic "STRT"
        int FormatVersion "1"
        int PageCount "Total de paginas 4KB"
        int CatalogRootPage "PageId"
        uint Checksum "FNV-1a"
    }
    TABLE_SCHEMA {
        string Name "Case-insensitive"
        int FirstDataPageId "PageId inicial"
    }
    WAL_RECORD {
        long Lsn "Sequencia monotonica"
        long TransactionId "Transacao ativa"
        byte Type "Begin/Insert/Commit/Abort"
        uint Crc "FNV-1a"
    }
```

### Formatos Binários em Disco

| Artefato | Extensão | Cabeçalho / Integridade | Estrutura |
|---|---|---|---|
| Banco de Dados | `.strata` | `STRT` (4B), Versão `1` (4B), PageCount (4B), CatalogRoot (4B), Checksum FNV-1a (4B) | Sequência de páginas 4.096 B (slotted e overflow) |
| Write-Ahead Log | `.wal` | Prefixo de tamanho (4B) + CRC FNV-1a final (4B) por registro | Log sequencial append-only (`Lsn`, `TxId`, `Type`, `Table`, `Key`, `Payload`) |
| Índice B+ | `.idx` | Magic `0x58444953` (`SIDX`), Versão `1`, Ordem, Contagem | Entradas folha ordenadas de 16 bytes (`Key: 8B`, `PageId: 4B`, `Slot: 4B`) |
| Manifesto Backup | `.manifest.json` | `formatVersion: 1`, `databaseSha256`, `databaseSizeBytes` | Metadados JSON validando cópia `.strata` |

---

</details>

## 🔄 Fluxos do Sistema

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Escrita Transacional e Recuperação Pós-Falha

```mermaid
sequenceDiagram
    autonumber
    participant C as 👤 Cliente / SQL
    participant TM as ⚙️ TransactionManager
    participant WAL as 📓 WriteAheadLog
    participant DB as 🗄️ StrataDatabase

    C->>TM: Begin()
    TM->>WAL: Append(Begin, LSN)
    C->>TM: RecordInsert(tabela, chave, linha)
    TM->>WAL: Append(Insert, payload + CRC)
    alt Confirmação Normal
        C->>TM: Commit()
        TM->>WAL: Append(Commit, LSN)
        DB->>DB: Grava SlottedPage e BPlusTree
    else Falha Antes do Commit
        Note over WAL,DB: Reabrir aciona TransactionManager.Recover(db)
        WAL-->>TM: Lê quadros íntegros (ignora cauda truncada)
        TM-->>DB: Reaplica somente Committed (descarta não confirmadas)
    end
```

### Planejamento e Execução SQL

```mermaid
flowchart TD
    Q["Texto SQL"] --> LEX["SqlLexer.TokenizeAll()"]
    LEX --> PARSE["SqlParser.ParseStatement()"]
    PARSE --> OPT["LogicalOptimizerPasses.OptimizeSelect()"]
    OPT --> PLAN["QueryPlanner.BuildPlan()"]
    PLAN -->|"pk = literal"| IDX["IndexSeekPlan (custo 1.5)"]
    PLAN -->|"outro filtro"| SEQ["SeqScanPlan + FilterPlan"]
    IDX --> EXEC["SqlExecutor / Pipeline Volcano"]
    SEQ --> EXEC
    EXEC --> FMT["SqlResultFormatter (Tabela / CSV / JSON)"]
```

### Ciclo de Estados e Savepoints

```mermaid
stateDiagram-v2
    [*] --> Ativa : Begin()
    Ativa --> Savepoint : CreateSavepoint(nome)
    Savepoint --> Ativa : RollbackToSavepoint(nome) / ReleaseSavepoint()
    Ativa --> Confirmada : Commit() [WAL fsync]
    Ativa --> Abortada : Rollback() / Deadlock (ST1401)
    Confirmada --> [*]
    Abortada --> [*]
```

---

</details>

## 🔐 Segurança

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Controles Implementados

| Controle | Implementação | Efeito |
|---|---|---|
| Validação de Cabeçalho | Checksum FNV-1a + assinatura `STRT` em `PageManager` | Rejeita arquivos adulterados ou inválidos (`ST0003`, `ST0005`) |
| Guarda de Versão de Formato | Checagem estrita `FormatVersion == 1` | Impede leitura silenciosa de formatos incompatíveis (`ST0004`, `ST0602`) |
| Verificação SHA-256 de Backup | Comparação criptográfica contra `.manifest.json` | Bloqueia restauração se o backup estiver corrompido (`ST0903`) |
| Substituição Atômica | Gravação em `.tmp.<guid>` + `File.Move(overwrite: true)` | Protege o arquivo original contra interrupções de escrita |
| Validação de Restrições | `ConstraintValidator` checando tipos, `NOT NULL`, `UNIQUE`, `CHECK` | Impede persistência de tuplas inválidas |
| Limite de Leitura Binária | Limite de 16 MB por quadro em `WriteAheadLog` | Evita alocação excessiva por cabeçalhos corrompidos |

### Limitações Conhecidas de Segurança

> [!WARNING]
> O `strata-sql` é um motor embarcado monoprocesso sem autenticação integrada, TLS ou criptografia nativa em repouso.

| Limitação | Risco | Caminho de Mitigação |
|---|---|---|
| Sem criptografia em disco | Leitores locais com acesso ao arquivo veem textos de `.strata`/`.wal` | Aplicar BitLocker/EFS no volume ou cifragem AES-GCM por página |
| Bloqueio exclusivo por arquivo | Múltiplos processos simultâneos recebem erro de compartilhamento | Centralizar escritas por meio de um serviço único |
| Sem usuários ou ACLs SQL | Qualquer chamador da API/CLI executa DDL/DML após abrir o arquivo | Restringir permissões ACL no sistema de arquivos |

---

</details>

## 🚀 Instalação & Execução

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Pré-requisitos

- Windows 10/11 com **PowerShell 5.1**
- **.NET 10 SDK** (`dotnet --version`)
- **Python 3.14** (`python --version`) para executar `scripts/auditar_codigo.py`

### Compilação

```powershell
# Restaurar usando o cache offline NuGet e compilar sem avisos
Set-Location C:\Users\victo\Documents\projects_github\strata-sql
dotnet restore --source "$env:USERPROFILE\.nuget\packages"
dotnet build --no-restore
```

### Execução

```powershell
# Executar o primeiro lote funcional (2 linhas, reabrir e buscar por chave)
dotnet run --no-build --project src/Strata.Cli -- demo-lote1

# Executar cenário completo de aceite (10.000 linhas, B+ vs varredura, rollback, crash)
dotnet run --no-build --project src/Strata.Cli -- demo-aceite

# Executar instruções SQL em arquivo .strata persistente
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\meu_banco.strata "CREATE TABLE itens (id INT PRIMARY KEY, nome TEXT NOT NULL);"
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\meu_banco.strata "EXPLAIN SELECT nome FROM itens WHERE id = 1;"

# Gerar e verificar backup atômico SHA-256
dotnet run --no-build --project src/Strata.Cli -- backup .\meu_banco.strata .\backups
```

| Script / Comando | Finalidade | Código de Saída Esperado |
|---|---|---|
| `scripts/demonstrar_strata.ps1` | Compilação, suíte xUnit, bateria CLI E2E e auditoria SLOC | `0` |
| `scripts/auditar_codigo.py` | Auditoria léxica por arquivo, hashes duplicados e CSV | `0` |
| `strata demo-aceite` | Validação automatizada de 10.000 linhas e recuperação | `0` |

| Propriedade de Build | Valor | Efeito |
|---|---|---|
| `TargetFramework` | `net10.0` | Alvo no runtime .NET 10 |
| `LangVersion` | `14` | Habilita recursos do C# 14 |
| `Nullable` | `enable` | Análise estática estrita de nulos |
| `TreatWarningsAsErrors` | `true` | Falha a compilação diante de qualquer aviso |

---

</details>

## 🧪 Testes Automatizados

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

### Arquitetura de Testes

```mermaid
flowchart LR
    U["Suítes Unitárias (xUnit)\nSlottedPage, B+ Tree, Lexer/Parser, MVCC, Locks"] --> I["Suítes de Integração\nPageManager + WAL + Catálogo + BufferPool"]
    I --> E2E["Aceite & E2E CLI\n10 mil linhas, Índice vs Varredura, Rollback, Crash"]
    E2E --> PS["Executor PowerShell\nscripts/demonstrar_strata.ps1"]
```

| Arquivo de Suíte | Foco | Cenários Principais |
|---|---|---|
| `Batch1PersistenceTests.cs` | Persistência inicial | Criar tabela, gravar 2 linhas, reabrir, buscar chave, rejeitar `ST0003`/`ST0004` |
| `Batch2WalAndRecoveryTests.cs` | WAL e recuperação | Despejo LRU, tolerância a cauda truncada no WAL, rollback e crash pré/pós commit |
| `Batch3BPlusTreeTests.cs` | Índice B+ | Comparação B+ vs varredura em 10.000 chaves, faixa e recarga `.idx` |
| `Batch4SqlParserTests.cs` | Parser SQL | DDL, DML, `JOIN`, `GROUP BY`, `ORDER BY`, `LIMIT`, subconsulta `IN`, impressor AST |
| `Batch5PlannerAndExecutorTests.cs` | Planejador e executor | Junções, `COUNT`/`SUM`, subconsultas, `EXPLAIN` (`IndexSeek` vs `SeqScan`), `NOT NULL` |
| `Batch6BackupAndReplTests.cs` | Backup e REPL | Backup/restauração, rejeição de backup adulterado (`ST0903`), comandos REPL PT-BR |
| `Batch7AcceptanceE2ETests.cs` | Aceite completo | 10.000 linhas persistidas, `UPDATE`/`DELETE`, `ROLLBACK`, crash pré e pós `COMMIT` |
| `Batch7StorageSubsystemsTests.cs` | Internos de disco | `FreeSpaceMap`, `SlottedPageCompactor`, `OverflowPageChain`, `PageHexInspector` |
| `Batch7WalLocksAndMvccTests.cs` | Concorrência e WAL | `CheckpointManager`, `WalInspector`, deadlocks no `LockManager` (`ST1401`), MVCC |
| `Batch7BufferAndIndexTests.cs` | Buffer e índices | `ClockReplacer`, `BufferPoolTelemetry`, `BPlusTreeIntegrityVerifier`, `RangeScanCursor` |
| `Batch7OptimizerAndConstraintsTests.cs` | Otimizador e regras | Erros `PRIMARY KEY`/`UNIQUE`/`CHECK`, histogramas, dobra de constantes, CSV/JSON |
| `Batch7CliFullFlowTests.cs` | CLI E2E | `demo-aceite`, `executar-sql`, `backup`, `restaurar` e códigos de saída |
| `Batch8VolcanoAndSortTests.cs` | Execução física | Pipeline Volcano, merge sort externo, sort-merge join, hash aggregate |
| `Batch8SecondaryAndCompositeIndexTests.cs` | Índices secundários | Busca por prefixo em texto e ordenação lexicográfica de chaves compostas |
| `Batch8SavepointWalAndIntegrityTests.cs` | Durabilidade extra | `SavepointCoordinator`, `WalCompactor`, `DatabaseIntegrityChecker`, `PageCacheWarmer` |
| `Batch8OptimizerDiffAndJoinOrderTests.cs` | Comparação de planos | Ordenação gulosa de junções e diff estrutural de planos |
| `Batch8BatchScriptAndDiagnosticsTests.cs` | Scripts e dicas | Divisor/executor de lotes `.sql`, sugestões Levenshtein e atalhos REPL |

### Executando os Testes

```powershell
# Executar toda a suíte sem restaurar pacotes
dotnet test --no-restore

# Executar verificação completa + CLI E2E + auditoria léxica
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/demonstrar_strata.ps1
```

---

</details>

## 📊 Métricas & Monitoramento

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

| Métrica | Valor Observado | Ferramenta / Fonte |
|---|---|---|
| Arquivos de Produção (`src/`) | 47 | `scripts/auditar_codigo.py` |
| Arquivos de Testes (`tests/`) | 17 | `scripts/auditar_codigo.py` |
| Scripts (`scripts/`) | 2 | `scripts/auditar_codigo.py` |
| Total de Arquivos Próprios | 66 | `INVENTARIO_ARQUIVOS.csv` |
| Linhas Efetivas Combinadas (SLOC) | 8.600+ | `scripts/auditar_codigo.py` |
| Arquivos Abaixo de 101 SLOC | 0 | `scripts/auditar_codigo.py` |
| Grupos de Duplicatas | 0 | `scripts/auditar_codigo.py` |
| Testes Automatizados Aprovados | 62 / 62 | `dotnet test --no-restore` |

| Sinal em Execução | Provedor | Saída |
|---|---|---|
| Taxa de Acertos e Latência do Buffer | `BufferPoolTelemetry` | Hits, misses, %, médias de leitura/escrita em us |
| Integridade do WAL | `WalInspector` | Monotonicidade LSN e lista de transações em aberto |
| Fragmentação de Páginas | `FreeSpaceMap` / `PageHexInspector` | % de bytes não nulos e candidatas à compactação |

```powershell
# Rodar auditoria léxica e inspecionar integridade do arquivo
python scripts/auditar_codigo.py
dotnet run --no-build --project src/Strata.Cli -- inspecionar .\meu_banco.strata
```

| Código de Saída | Constante | Significado |
|---|---|---|
| `0` | `Program.ExitOk` | Operação concluída com sucesso |
| `1` | `Program.ExitError` | Erro de armazenamento, SQL, restrição ou integridade |
| `2` | `Program.ExitUsageError` | Argumentos inválidos ou comando desconhecido |
| `3` | `Program.ExitIoError` | Arquivo ausente ou falha de E/S |

---

</details>

## ⚠️ Limitações Conhecidas

<details>
<summary>▶️ <strong>Clique para expandir / recolher esta seção</strong></summary>

> [!IMPORTANT]
> Embora todos os recursos relacionais centrais e critérios de aceite estejam implementados e aprovados (`62/62`), a meta estrita de escala (`python scripts/auditar_codigo.py --estrito`) ainda não foi atingida (`66 / 1.001` arquivos).

| Categoria | Questão | Estado |
|---|---|---|
| Cota de Escala | `auditar_codigo.py --estrito` exige 1.001 arquivos próprios `>= 101` SLOC (`66` implementados) | ⚠️ Aberto |
| Adaptação de Linguagem | Implementado em C# 14 / .NET 10 pela ausência de `rustc`/`cargo` no host Windows | ➕ Intencional |
| Escopo da Gramática SQL | Caminho rápido de chave primária única (`IndexSeekPlan`) vs índices secundários via API | ⚠️ Aberto |
| Alteração DDL | `ALTER TABLE` / `DROP TABLE` ainda não integrados ao `SqlExecutor` | ⚠️ Aberto |
| Acesso Concorrente | Bloqueio exclusivo monoprocesso (`FileShare.None`) sobre `.strata` | ➕ Intencional |
| Atomicidade em Disco | Rejeição de versão/cabeçalho corrompido e backup SHA-256 testados | ✅ Corrigido |
| Qualidade SLOC | Todos os arquivos respeitam o mínimo individual `>= 101` SLOC sem duplicatas | ✅ Corrigido |
| Cenário de Aceite | 10.000 linhas, índice B+ vs varredura, rollback e crash recovery validados | ✅ Corrigido |

> [!TIP]
> O próximo passo de maior valor é continuar expandindo os lotes modulares (Lote 9+) até atingir 1.001 arquivos próprios com `>= 101` SLOC e aprovação em `python scripts/auditar_codigo.py --estrito`.

---

</details>

<div align="center">

---

### 🗄️ strata-sql

*Páginas duráveis, planos previsíveis, zero suposições.*

![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square)
![xUnit](https://img.shields.io/badge/Testes-62%2F62-brightgreen?style=flat-square)
![Avisos](https://img.shields.io/badge/Avisos-0-success?style=flat-square)

<br/>

```
"Os logs lembram o que a memória esquece;
os índices transformam varreduras inteiras em passos únicos."
```

</div>
