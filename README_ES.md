<div align="center">

**🌐 Choose Language / Selecione o Idioma / Elija el Idioma**

[![🇺🇸 English](https://img.shields.io/badge/🇺🇸%20English-README.md-005CA5?style=for-the-badge)](README.md)&nbsp;&nbsp;&nbsp;[![🇧🇷 Português](https://img.shields.io/badge/🇧🇷%20Português-README__PT.md-009C3B?style=for-the-badge)](README_PT.md)&nbsp;&nbsp;&nbsp;[![🇪🇸 Español](https://img.shields.io/badge/🇪🇸%20Español-Actual-C60B1E?style=for-the-badge)](README_ES.md)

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
              Motor de Base de Datos Relacional Embebido con Árboles B+, WAL y Planificador SQL
```

---

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet)
![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=for-the-badge&logo=csharp)
![xUnit](https://img.shields.io/badge/xUnit-2.9.3-FF6D00?style=for-the-badge)
![Python](https://img.shields.io/badge/Python-3.14-3776AB?style=for-the-badge&logo=python)
![PowerShell](https://img.shields.io/badge/PowerShell-5.1-012456?style=for-the-badge&logo=powershell)
![Platform](https://img.shields.io/badge/Windows-Native-0078D6?style=for-the-badge&logo=windows)

<br/>

> **Una base de datos relacional embebida autónoma escrita en C# 14 / .NET 10 sin dependencias externas en tiempo de ejecución.**
> Incluye páginas de 4 KB con ranuras, índices B+, recuperación WAL tras fallos, bloqueos MVCC/2PL, parser SQL, inspector de planes y consola interactiva.

<br/>

![Archivos Propios](https://img.shields.io/badge/Archivos%20Propios-66-blue?style=flat-square)
![SLOC Efectivo](https://img.shields.io/badge/SLOC%20Efectivo-8.600%2B-green?style=flat-square)
![Pruebas](https://img.shields.io/badge/Pruebas-62%2F62%20Aprobadas-brightgreen?style=flat-square)
![Advertencias](https://img.shields.io/badge/Advertencias-0-success?style=flat-square)
![Duplicados](https://img.shields.io/badge/Duplicados-0-brightgreen?style=flat-square)

</div>

---

## 📑 Tabla de Contenidos

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

<table>
<tr>
<td valign="top" width="50%">

**🏗️ Sistema**
- [🌟 Visión General](#-visión-general)
- [🏗️ Arquitectura del Sistema](#️-arquitectura-del-sistema)
- [🛠️ Stack Tecnológico](#️-stack-tecnológico)
- [🎨 Patrones de Diseño Aplicados](#-patrones-de-diseño-aplicados)
- [📁 Estructura del Proyecto](#-estructura-del-proyecto)

**📦 Módulos**
- [📦 Módulos del Sistema](#-módulos-del-sistema)

</td>
<td valign="top" width="50%">

**💼 Negocio**
- [💼 Reglas de Negocio](#-reglas-de-negocio)
- [✅ Requisitos Funcionales](#-requisitos-funcionales)
- [⚡ Requisitos No Funcionales](#-requisitos-no-funcionales)

**📐 Diseño y Operación**
- [🗄️ Modelo de Datos](#️-modelo-de-datos)
- [🔄 Flujos del Sistema](#-flujos-del-sistema)
- [🔐 Seguridad](#-seguridad)
- [🚀 Instalación y Ejecución](#-instalación-y-ejecución)
- [🧪 Pruebas Automatizadas](#-pruebas-automatizadas)
- [📊 Métricas y Monitoreo](#-métricas-y-monitoreo)
- [⚠️ Limitaciones Conocidas](#️-limitaciones-conocidas)

</td>
</tr>
</table>

---

</details>

## 🌟 Visión General

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

`strata-sql` es un sistema de gestión de bases de datos relacional embebido diseñado para persistir tablas de forma durable en archivos paginados (`.strata`), protegidos mediante un registro de escritura anticipada binario (`.wal`) e indexados con archivos de árbol B+ en disco (`.idx`). Dado que `rustc` y `cargo` no están disponibles en el host Windows, la arquitectura se adaptó limpiamente a **.NET 10 (C# 14)** con `TreatWarningsAsErrors=true` y `Nullable=enable`, manteniendo cero dependencias externas en producción.

El motor puede invocarse directamente desde código C# (`StrataDatabase`, `SqlExecutor`, `TransactionManager`) o mediante su CLI y REPL interactivo en portugués de Brasil (`strata-sql`), permitiendo inspeccionar planes físicos con `EXPLAIN`, comparar búsquedas indexadas frente a barridos secuenciales en 10.000 filas, verificar recuperación tras fallos antes y después de `COMMIT` y generar copias de seguridad consistentes con manifiestos SHA-256.

### 🎯 Objetivos del Sistema

| Objetivo | Descripción |
|---|---|
| 🧱 **Almacenamiento Paginado** | Persistir esquemas y filas variables en páginas fijas de 4.096 bytes con checksum FNV-1a (`PageManager`, `SlottedPage`). |
| 📓 **Recuperación ACID** | Garantizar atomicidad y durabilidad mediante `WriteAheadLog`, `CheckpointManager`, `SavepointCoordinator` y replay Redo/Undo. |
| 🌲 **Búsquedas Indexadas Rápidas** | Mantener árboles B+ persistentes de orden 32 (`BPlusTreeIndex`), índices secundarios de texto y claves compuestas. |
| 🔍 **Motor SQL Relacional** | Tokenizar, analizar, optimizar y ejecutar `CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE`, `JOIN`, `GROUP BY`, subconsultas y `EXPLAIN`. |
| 📊 **Optimización por Costos** | Recolectar histogramas equi-ancho (`StatisticsCollector`), simplificar constantes y comparar planes físicos (`QueryPlanDiffTool`). |
| 🔒 **Control de Concurrencia** | Proveer bloqueo en dos fases con detección de interbloqueos (`LockManager`) y cadenas MVCC (`MvccVersionChain`). |
| 💾 **Respaldos Consistentes** | Crear copias atómicas de base y WAL verificadas mediante manifiestos SHA-256 (`ConsistentBackupManager`). |
| 💬 **CLI y REPL Contextual** | Proveer consola SQL interactiva, atajos, ayuda contextual y códigos de salida estandarizados. |

---

</details>

## 🏗️ Arquitectura del Sistema

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Diagrama de Módulos

```mermaid
flowchart TB
    subgraph CLI["Capa Consola y CLI (Strata.Cli)"]
        P["Program.cs\nDespachador CLI"]
        REPL["SqlConsoleRepl\nConsola Interactiva"]
        SH["ReplShortcutHandler\nAtajos y Exportación"]
    end

    subgraph SQL["Capa SQL y Optimizador (Strata.Core)"]
        LEX["SqlLexer y SqlParser\nLéxico y AST Recursivo"]
        OPT["QueryPlanner\nStatisticsCollector y PlanDiff"]
        EXE["SqlExecutor y Volcano\nExternalMergeSort y HashAgg"]
    end

    subgraph TX["Concurrencia y Durabilidad (Strata.Core)"]
        TM["TransactionManager\nSavepoints y Redo/Undo"]
        WAL["WriteAheadLog\nCheckpointManager y Compactor"]
        CC["LockManager (2PL)\nMvccVersionChain"]
    end

    subgraph STOR["Almacenamiento e Índices (Strata.Core)"]
        BP["BufferPoolManager\nClockReplacer y Telemetria"]
        PM["PageManager y SlottedPage\nFSM, Overflow y Compactador"]
        BT["BPlusTreeIndex\nSecondaryIndex e Integridad"]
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

### Capas Arquitectónicas

```mermaid
flowchart LR
    L1["CLI y REPL\nStrata.Cli"] --> L2["Parser SQL y Planificador\nStrata.Core.Sql / Optimizer"]
    L2 --> L3["Ejecución Volcano y Restricciones\nStrata.Core.Execution / Constraints"]
    L3 --> L4["WAL, Bloqueos 2PL, MVCC y Buffer\nStrata.Core.Wal / Transactions / Buffer"]
    L4 --> L5["Páginas 4 KB y Árboles B+\nStrata.Core.Storage / Index"]

    style L1 fill:#1565C0,color:#fff
    style L2 fill:#2E7D32,color:#fff
    style L3 fill:#6A1B9A,color:#fff
    style L4 fill:#BF360C,color:#fff
    style L5 fill:#1e3a5f,color:#fff
```

---

</details>

## 🛠️ Stack Tecnológico

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

<table>
<thead>
<tr>
<th>Capa</th>
<th>Tecnología</th>
<th>Versión</th>
<th>Propósito</th>
</tr>
</thead>
<tbody>
<tr>
<td rowspan="2">Núcleo de Ejecución</td>
<td>.NET SDK</td>
<td>10.0</td>
<td>Runtime administrado, E/S con Span/BinaryPrimitives y compilación JIT</td>
</tr>
<tr>
<td>Lenguaje C#</td>
<td>14.0</td>
<td>Lenguaje principal con <code>Nullable=enable</code> y <code>TreatWarningsAsErrors=true</code></td>
</tr>
<tr>
<td rowspan="2">Pruebas</td>
<td>xUnit</td>
<td>2.9.3</td>
<td>Pruebas unitarias, integración, crash recovery y E2E de 10.000 filas</td>
</tr>
<tr>
<td>Microsoft.NET.Test.Sdk</td>
<td>18.8.1</td>
<td>Anfitrión de pruebas con <code>xunit.runner.visualstudio</code> 3.1.4</td>
</tr>
<tr>
<td rowspan="2">Herramientas y Auditoría</td>
<td>Python</td>
<td>3.14</td>
<td>Auditor léxico de SLOC y duplicados (<code>scripts/auditar_codigo.py</code>)</td>
</tr>
<tr>
<td>Windows PowerShell</td>
<td>5.1</td>
<td>Automatización de compilación, pruebas CLI E2E y demostración (<code>scripts/demonstrar_strata.ps1</code>)</td>
</tr>
</tbody>
</table>

---

</details>

## 🎨 Patrones de Diseño Aplicados

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

| Patrón | Dónde | Justificación |
|---|---|---|
| **Iterador Volcano** | `src/Strata.Core/Execution/VolcanoOperators.cs` | Transmite tuplas bajo demanda (`Open`/`TryNext`/`Close`) entre operadores |
| **Write-Ahead Logging** | `src/Strata.Core/Wal/WriteAheadLog.cs` | Persiste registros con checksum FNV-1a antes de modificar páginas de datos |
| **2PL + Grafo de Espera** | `src/Strata.Core/Transactions/LockManager.cs` | Administra bloqueos `Shared`/`Exclusive` y detecta ciclos por DFS |
| **Cadena MVCC** | `src/Strata.Core/Transactions/MvccVersionChain.cs` | Gestiona visibilidad por snapshot (`Xmin`/`Xmax`) sin bloquear lectores |
| **Clock / Segunda Oportunidad** | `src/Strata.Core/Buffer/ClockReplacer.cs` | Selecciona víctimas de desalojo en el Buffer Pool en tiempo O(1) amortizado |
| **Planificador por Costos** | `src/Strata.Core/Optimizer/QueryPlanner.cs` | Elige `IndexSeekPlan` vs `SeqScanPlan` según `TableStatistics` |
| **Slotted Page** | `src/Strata.Core/Storage/SlottedPage.cs` | Empaqueta registros variables desde el final de la página con directorio de ranuras |
| **Reemplazo Atómico Temp** | `src/Strata.Core/Storage/ConsistentBackupManager.cs` | Graba archivos temporales y manifiestos SHA-256 antes del reemplazo atómico |

---

</details>

## 📁 Estructura del Proyecto

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

```text
strata-sql/                                    # Directorio raíz del repositorio
├── 📂 src/
│   ├── 📂 Strata.Core/                        # Biblioteca núcleo del motor relacional
│   │   ├── 📂 Buffer/                         # BufferPoolManager, ClockReplacer, BufferPoolTelemetry
│   │   ├── 📂 Catalog/                        # SchemaCatalog, TableSchema, ColumnDefinition
│   │   ├── 📂 Constraints/                    # ConstraintValidator (PK, UNIQUE, NOT NULL, CHECK)
│   │   ├── 📂 Engine/                         # StrataDatabase y modelo DbValue
│   │   ├── 📂 Execution/                      # VolcanoOperators, ExternalMergeSorter, SortMergeJoinOperator, HashAggregateOperator
│   │   ├── 📂 Index/                          # BPlusTreeIndex, BPlusTreeIntegrityVerifier, RangeScanCursor, SecondaryStringIndex, CompositeKeyEncoder
│   │   ├── 📂 Optimizer/                      # QueryPlanner, StatisticsCollector, LogicalOptimizerPasses, JoinOrderCostEstimator, QueryPlanDiffTool
│   │   ├── 📂 Sql/                            # SqlLexer, SqlAst, SqlParser, SqlExecutor, SqlResultFormatter, SqlBatchScriptRunner, SqlDiagnosticSuggester
│   │   ├── 📂 Storage/                        # PageManager, SlottedPage, FreeSpaceMap, SlottedPageCompactor, OverflowPageChain, PageHexInspector, ConsistentBackupManager, DatabaseIntegrityChecker, PageCacheWarmer
│   │   ├── 📂 Transactions/                   # TransactionManager, LockManager, MvccVersionChain, SavepointCoordinator
│   │   └── 📂 Wal/                            # WriteAheadLog, CheckpointManager, WalInspector, WalCompactor
│   └── 📂 Strata.Cli/                         # Punto de entrada CLI y REPL interactivo
│       ├── 📄 Program.cs                      # Subcomandos CLI (demo-lote1, demo-aceite, executar-sql, backup, restaurar, inspecionar)
│       ├── 📄 SqlConsoleRepl.cs               # Consola SQL interactiva con ayuda contextual
│       └── 📄 ReplShortcutHandler.cs          # Atajos (.atalhos, .estatisticas, .exportar-csv)
├── 📂 tests/
│   └── 📂 Strata.Core.Tests/                  # 17 suites xUnit (Lotes 1–8) de pruebas unitarias, integración y E2E
├── 📂 scripts/
│   ├── 📄 auditar_codigo.py                   # Auditor léxico de SLOC, duplicados e inventario CSV
│   └── 📄 demonstrar_strata.ps1               # Script reproducible de compilación, pruebas, CLI y auditoría
├── 📄 StrataSql.sln                           # Archivo de solución .NET 10
├── 📄 PLANO.md                                # Plan arquitectónico y matriz de requisitos
├── 📄 PROGRESSO.md                            # Bitácora cronológica por lotes
├── 📄 ARQUITETURA.md                          # Resumen de capas
├── 📄 MODULOS.md                              # Índice de módulos
├── 📄 DECISOES_TECNICAS.md                    # Registro de decisiones técnicas
├── 📄 PENDENCIAS.md                           # Pendientes hacia la meta de escala
├── 📄 INVENTARIO_ARQUIVOS.csv                 # Inventario CSV generado por el auditor
├── 📄 README.md                               # Documentación principal en inglés
├── 📄 README_PT.md                            # Documentación en portugués
└── 📄 README_ES.md                            # Documentación en español
```

---

</details>

## 📦 Módulos del Sistema

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Almacenamiento y Páginas (`Strata.Core.Storage`)
Gestiona páginas de 4.096 bytes (`STRT`, cabecera v1, checksum FNV-1a), directorios de ranuras variables, compactación preservando IDs, páginas de desbordamiento enlazadas, mapas de espacio libre y verificación física.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `PageManager` | `OpenOrCreate`, `AllocatePage`, `ReadPage`, `WritePage` | E/S paginada de 4 KB con validación de corrupción y versión (`ST0001`–`ST0010`) |
| `SlottedPage` | `TryInsert`, `TryGetRecord`, `DeleteRecord`, `EnumerateLiveRecords` | Almacenamiento variable por página de 4 KB |
| `FreeSpaceMap` | `UpdatePage`, `FindPageWithFreeSpace`, `FindCompactionCandidates` | Seguimiento de ocupación (`Full`..`Empty`) |
| `OverflowPageChain` | `WriteLargePayload`, `ReadLargePayload`, `CountChainPages` | Encadena páginas adicionales para valores > 4.084 bytes |
| `ConsistentBackupManager` | `CreateBackup`, `VerifyBackup`, `RestoreBackup`, `CleanupOrphanTempFiles` | Respaldos atómicos con manifiesto SHA-256 |
| `DatabaseIntegrityChecker` | `CheckFile`, `FormatReport` | Verifica cabecera, catálogo, cadenas de páginas y JSON |

---

### Capa Buffer Pool (`Strata.Core.Buffer`)
Mantiene marcos en memoria RAM con control de fijación (`PinCount`), seguimiento de páginas sucias, telemetría de aciertos y precarga de arranque.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `BufferPoolManager` | `FetchPage`, `UnpinPage`, `FlushPage`, `FlushAll` | Caché de capacidad fija con desalojo LRU |
| `ClockReplacer` | `Pin`, `Unpin`, `RecordAccess`, `TryPickVictim` | Selección circular por Segunda Oportunidad |
| `BufferPoolTelemetry` | `CaptureSnapshot`, `EvaluateHealthWarnings`, `FormatReport` | Tasas de aciertos/fallos y latencias en microsegundos |

---

### WAL, Transacciones y Concurrencia (`Strata.Core.Wal` y `Transactions`)
Ofrece semántica atómica de `COMMIT`/`ROLLBACK`, tolerancia a colas truncadas en WAL, puntos de guardado, compactación del registro, bloqueos 2PL y cadenas MVCC.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `WriteAheadLog` | `OpenOrCreate`, `Append`, `ReadAllRecords`, `Truncate` | Log binario secuencial con LSN y checksum FNV-1a |
| `TransactionManager` | `Begin`, `RecordInsert`, `Commit`, `Rollback`, `Recover` | Ciclo transaccional y recuperación Redo/Undo |
| `SavepointCoordinator` | `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` | Reversión parcial dentro de transacciones activas |
| `LockManager` | `TryAcquire`, `ReleaseAll`, `HasCycleFrom` | Bloqueos Shared/Exclusive con detección de interbloqueo (`ST1401`) |
| `MvccVersionChain` | `InsertVersion`, `DeleteLatestVisible`, `ReadVisible`, `VacuumDeadVersions` | Aislamiento por snapshot y recolección de versiones muertas |

---

### Indexación y Catálogo (`Strata.Core.Catalog` e `Index`)
Persiste esquemas relacionales y mantiene árboles B+ primarios, índices secundarios de texto con búsqueda por prefijo y claves binarias compuestas ordenables.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `SchemaCatalog` | `RegisterTable`, `TryGetTable`, `SaveTo`, `LoadFrom` | Catálogo persistido en la página raíz |
| `BPlusTreeIndex` | `Insert`, `TryFind`, `RangeSearch`, `SaveToFile`, `LoadFromFile` | Árvore B+ de orden configurable en archivo `.idx` |
| `BPlusTreeIntegrityVerifier` | `Verify`, `AssertValid`, `VerifyPersistenceParity` | Valida orden estricto de hojas y paridad de punteros |
| `SecondaryStringIndex` | `Add`, `FindExact`, `FindByPrefix`, `FindRange` | Índice ordenado para texto con búsqueda por prefijo |
| `CompositeKeyEncoder` | `Encode`, `CompareEncoded`, `EncodePrefixBounds` | Codificación big-endian preservando orden lexicográfico |

---

### SQL, Restricciones, Ejecución y Optimizador (`Strata.Core.Sql`, `Execution`, `Optimizer`)
Analiza sentencias SQL, valida restricciones, calcula histogramas, optimiza planes y ejecuta consultas relacionales.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `SqlLexer` y `SqlParser` | `TokenizeAll`, `ParseStatement` | Léxico y parser para DDL/DML/JOIN/GROUP BY/IN/`EXPLAIN` |
| `SqlExecutor` | `ExecuteSql`, `ExecuteStatement` | Ejecución de DDL, DML, joins, agregaciones, subconsultas y `EXPLAIN` |
| `VolcanoOperators` | `TableScanOperator`, `FilterOperator`, `ProjectionLimitOperator` | Operadores físicos en flujo bajo demanda |
| `ExternalMergeSorter` y `SortMergeJoinOperator` | `Sort`, `ExecuteEquiJoin`, `ExecuteLeftAntiJoin` | Merge sort externo en K vías y sort-merge join |
| `QueryPlanner` y `StatisticsCollector` | `BuildPlan`, `CollectForTable`, `EstimateRangeSelectivity` | Costo con histogramas y selección de `IndexSeek` |

---

### CLI y Consola Interactiva (`Strata.Cli`)
Provee subcomandos en portugués y atajos REPL con códigos de salida estandarizados.

| Componente | APIs Clave | Responsabilidad |
|---|---|---|
| `Program` | `Main`, `Execute` | Despachador CLI (`demo-lote1`, `demo-aceite`, `executar-sql`, `backup`, `restaurar`, `inspecionar`) |
| `SqlConsoleRepl` | `Run`, `RenderResult` | Consola SQL interactiva con formato tabular y recuperación |
| `ReplShortcutHandler` | `TryHandleDotCommand`, `PrintShortcuts` | Comandos `.atalhos`, `.estatisticas`, `.exportar-csv`, `.validar` |

---

</details>

## 💼 Reglas de Negocio

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Reglas de Integridad y Validación de Datos

| # | Regla | Imposición |
|---|---|---|
| RN-01 | Los archivos de base de datos deben iniciar con `STRT`, `FormatVersion = 1` y checksum FNV-1a válido | Impuesto en `PageManager.OpenOrCreate` (`ST0003`–`ST0005`) |
| RN-02 | Las columnas `NOT NULL` (`IsNullable = false`) rechazan `NULL` antes de escribir en disco | Impuesto en `StrataDatabase.InsertRow` y `ConstraintValidator` (`ST0202`) |
| RN-03 | Las columnas de clave primaria y `UNIQUE` rechazan valores duplicados en la tabla | Impuesto en `ConstraintValidator.ValidateInsert` (`ST1003`) |
| RN-04 | Las reglas `CHECK` registradas rechazan enteros fuera de condición antes de mutar páginas | Impuesto en `ConstraintValidator.ValidateInsert` (`ST1004`) |

### Reglas de Durabilidad y Concurrencia

| # | Regla | Imposición |
|---|---|---|
| RN-05 | Solo transacciones con un registro `WalRecordType.Commit` sobreviven a la recuperación | Impuesto en `TransactionManager.Recover` |
| RN-06 | Registros truncados o con CRC inválido al final de `.wal` se descartan al reabrir | Impuesto en `WriteAheadLog.ReadRecordsFromStream` |
| RN-07 | Los ciclos de espera entre poseedores de bloqueos `Shared`/`Exclusive` fallan por deadlock | Impuesto en `LockManager.RegisterWaitAndDetectDeadlock` (`ST1401`) |
| RN-08 | Las restauraciones de respaldo validan el hash SHA-256 antes de sobrescrever el destino | Impuesto en `ConsistentBackupManager.RestoreBackup` (`ST0903`) |

---

</details>

## ✅ Requisitos Funcionales

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

| ID | Requisito | Prioridad | Estado |
|---|---|---|---|
| RF-01 | Asignador de páginas fijas de 4.096 bytes y almacenamiento con ranuras | 🔴 Alta | ✅ Implementado |
| RF-02 | Catálogo persistido de tablas y columnas (`INT`, `TEXT`, `REAL`, `BOOL`) | 🔴 Alta | ✅ Implementado |
| RF-03 | Buffer Pool con desalojo LRU, Clock, pin counts y telemetría | 🔴 Alta | ✅ Implementado |
| RF-04 | Write-Ahead Log binario con checksum y tolerancia a cola truncada | 🔴 Alta | ✅ Implementado |
| RF-05 | Transacciones (`BEGIN`, `COMMIT`, `ROLLBACK`), savepoints y recuperación | 🔴 Alta | ✅ Implementado |
| RF-06 | Índice B+ persistente con búsqueda exacta y por rango | 🔴 Alta | ✅ Implementado |
| RF-07 | Comparación entre búsqueda indexada y barrido secuencial en 10.000 filas | 🔴 Alta | ✅ Implementado |
| RF-08 | Lexer y parser SQL (`DDL`, `DML`, `JOIN`, `GROUP BY`, subconsulta `IN`) | 🔴 Alta | ✅ Implementado |
| RF-09 | Planificador por costos `QueryPlanner` con inspección `EXPLAIN` | 🔴 Alta | ✅ Implementado |
| RF-10 | Validación de `PRIMARY KEY`, `NOT NULL`, `UNIQUE` y `CHECK` | 🔴 Alta | ✅ Implementado |
| RF-11 | Histogramas equi-ancho y estimación de selectividad | 🟡 Media | ✅ Implementado |
| RF-12 | Operadores Volcano, external merge sort, sort-merge join y hash aggregates | 🟡 Media | ✅ Implementado |
| RF-13 | Bloqueo en dos fases con detección de deadlocks y cadenas MVCC | 🟡 Media | ✅ Implementado |
| RF-14 | Respaldo consistente atómico y restauración verificada con SHA-256 | 🔴 Alta | ✅ Implementado |
| RF-15 | CLI y REPL con atajos y códigos de salida estandarizados | 🟡 Media | ✅ Implementado |
| RF-16 | Auditor léxico reproducible de SLOC y duplicados (`scripts/auditar_codigo.py`) | 🔴 Alta | ✅ Implementado |
| RF-17 | Meta obligatoria de escala (`>= 1.001` archivos propios `>= 101` SLOC cada uno) | 🔴 Alta | ⚠️ Parcial |

---

</details>

## ⚡ Requisitos No Funcionais

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

| ID | Categoría | Requisito | Meta |
|---|---|---|---|
| RNF-01 | ⚡ Rendimiento | Búsqueda B+ en 10.000 filas visita O(log N) nodos | Verificado <= 5 nodos visitados |
| RNF-02 | 🛡️ Fiabilidad | La reapertura conserva solo transacciones confirmadas tras fallo | Verificado en `Batch2`, `Batch7`, `demo-aceite` |
| RNF-03 | 💾 Durabilidad | Cortes durante escritura o respaldo nunca corrompen el original | Escritura temporal atómica + SHA-256 |
| RNF-04 | 🔍 Mantenibilidad | Cero advertencias del compilador en toda la solución | `TreatWarningsAsErrors=true` (0 advertencias) |
| RNF-05 | 📏 Calidad de Código | Cero archivos duplicados y cero archivos menores a 101 SLOC | Verificado con `auditar_codigo.py` (`0` duplicados, `0` < 101) |
| RNF-06 | 🌐 Usabilidad | Mensajes, ayuda y sugerencias contextuales en consola | Salida UTF-8 + `SqlDiagnosticSuggester` |
| RNF-07 | 🔒 Aislamiento | Visibilidad por snapshot y detección de ciclos entre transacciones | `MvccVersionChain` + `LockManager` |
| RNF-08 | 🧪 Comprobabilidad | Suite xUnit determinística ejecutable sin red | 62/62 aprobadas con `dotnet test` |

---

</details>

## 🗄️ Modelo de Datos

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Diagrama Entidad-Relación

```mermaid
erDiagram
    DATABASE_HEADER ||--|| SCHEMA_CATALOG : "apunta via CatalogRootPage"
    SCHEMA_CATALOG ||--o{ TABLE_SCHEMA : contiene
    TABLE_SCHEMA ||--|{ COLUMN_DEFINITION : define
    TABLE_SCHEMA ||--|{ SLOTTED_PAGE : "paginas enlazadas"
    SLOTTED_PAGE ||--o{ DB_ROW : almacena
    TABLE_SCHEMA ||--o| BPLUS_TREE_INDEX : "indice clave primaria"
    WRITE_AHEAD_LOG ||--o{ WAL_RECORD : adjunta
    BACKUP_MANIFEST }o--|| DATABASE_HEADER : "verifica SHA-256"

    DATABASE_HEADER {
        string Magic "STRT"
        int FormatVersion "1"
        int PageCount "Total paginas 4KB"
        int CatalogRootPage "PageId"
        uint Checksum "FNV-1a"
    }
    TABLE_SCHEMA {
        string Name "Case-insensitive"
        int FirstDataPageId "PageId inicial"
    }
    WAL_RECORD {
        long Lsn "Secuencia monotonica"
        long TransactionId "Transaccion activa"
        byte Type "Begin/Insert/Commit/Abort"
        uint Crc "FNV-1a"
    }
```

### Formatos Binarios en Disco

| Artefacto | Extensión | Cabecera / Integridad | Estructura |
|---|---|---|---|
| Base de Datos | `.strata` | `STRT` (4B), Versión `1` (4B), PageCount (4B), CatalogRoot (4B), Checksum FNV-1a (4B) | Secuencia de páginas 4.096 B (ranuras y overflow) |
| Write-Ahead Log | `.wal` | Prefijo de longitud (4B) + CRC FNV-1a final (4B) por registro | Log secuencial append-only (`Lsn`, `TxId`, `Type`, `Table`, `Key`, `Payload`) |
| Índice B+ | `.idx` | Magic `0x58444953` (`SIDX`), Versión `1`, Orden, Conteo | Entradas hoja ordenadas de 16 bytes (`Key: 8B`, `PageId: 4B`, `Slot: 4B`) |
| Manifiesto Respaldo | `.manifest.json` | `formatVersion: 1`, `databaseSha256`, `databaseSizeBytes` | Metadatos JSON que validan copia `.strata` |

---

</details>

## 🔄 Flujos del Sistema

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Escritura Transaccional y Recuperación tras Fallo

```mermaid
sequenceDiagram
    autonumber
    participant C as 👤 Cliente / SQL
    participant TM as ⚙️ TransactionManager
    participant WAL as 📓 WriteAheadLog
    participant DB as 🗄️ StrataDatabase

    C->>TM: Begin()
    TM->>WAL: Append(Begin, LSN)
    C->>TM: RecordInsert(tabla, clave, fila)
    TM->>WAL: Append(Insert, payload + CRC)
    alt Confirmación Normal
        C->>TM: Commit()
        TM->>WAL: Append(Commit, LSN)
        DB->>DB: Graba SlottedPage y BPlusTree
    else Fallo Antes del Commit
        Note over WAL,DB: Reabrir ejecuta TransactionManager.Recover(db)
        WAL-->>TM: Lee registros íntegros (ignora cola truncada)
        TM-->>DB: Reaplica solo Committed (descarta no confirmadas)
    end
```

### Planificación y Ejecución SQL

```mermaid
flowchart TD
    Q["Texto SQL"] --> LEX["SqlLexer.TokenizeAll()"]
    LEX --> PARSE["SqlParser.ParseStatement()"]
    PARSE --> OPT["LogicalOptimizerPasses.OptimizeSelect()"]
    OPT --> PLAN["QueryPlanner.BuildPlan()"]
    PLAN -->|"pk = literal"| IDX["IndexSeekPlan (costo 1.5)"]
    PLAN -->|"otro filtro"| SEQ["SeqScanPlan + FilterPlan"]
    IDX --> EXEC["SqlExecutor / Pipeline Volcano"]
    SEQ --> EXEC
    EXEC --> FMT["SqlResultFormatter (Tabla / CSV / JSON)"]
```

### Ciclo de Estados y Puntos de Guardado

```mermaid
stateDiagram-v2
    [*] --> Activa : Begin()
    Activa --> Savepoint : CreateSavepoint(nombre)
    Savepoint --> Activa : RollbackToSavepoint(nombre) / ReleaseSavepoint()
    Activa --> Confirmada : Commit() [WAL fsync]
    Ativa --> Abortada : Rollback() / Deadlock (ST1401)
    Confirmada --> [*]
    Abortada --> [*]
```

---

</details>

## 🔐 Seguridad

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Controles Implementados

| Control | Implementación | Efecto |
|---|---|---|
| Validación de Cabecera | Checksum FNV-1a + firma `STRT` en `PageManager` | Rechaza archivos adulterados o inválidos (`ST0003`, `ST0005`) |
| Guardia de Versión de Formato | Verificación estricta `FormatVersion == 1` | Impide lecturas silenciosas con desajuste binario (`ST0004`, `ST0602`) |
| Verificación SHA-256 de Respaldo | Comparación criptográfica contra `.manifest.json` | Aborta la restauración si el respaldo está corrupto (`ST0903`) |
| Reemplazo Atómico | Escritura en `.tmp.<guid>` + `File.Move(overwrite: true)` | Protege el archivo original ante cortes durante escritura o respaldo |
| Validación de Restricciones | `ConstraintValidator` verificando tipos, `NOT NULL`, `UNIQUE`, `CHECK` | Bloquea filas inválidas antes de persistir |
| Lectura Binaria Acotada | Límite máximo de 16 MB por registro en `WriteAheadLog` | Previene asignaciones excesivas por cabeceras dañadas |

### Limitaciones Conocidas de Seguridad

> [!WARNING]
> `strata-sql` es un motor embebido monoproceso sin autenticación integrada, TLS ni cifrado en reposo.

| Limitación | Riesgo | Ruta de Mitigación |
|---|---|---|
| Sin cifrado en disco | Lectores locales con acceso al archivo pueden inspeccionar textos en `.strata`/`.wal` | Proteger el volumen con BitLocker/EFS o cifrado AES-GCM por página |
| Bloqueo exclusivo de archivo | Múltiples procesos concurrentes reciben rechazo por `FileShare.None` | Enrutar escrituras mediante un único servidor de aplicación |
| Sin usuarios ni ACLs SQL | Cualquier invocador de la API/CLI ejecuta DDL/DML al abrir el archivo | Aplicar permisos ACL del sistema operativo |

---

</details>

## 🚀 Instalación y Ejecución

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Prerrequisitos

- Windows 10/11 con **PowerShell 5.1**
- **.NET 10 SDK** (`dotnet --version`)
- **Python 3.14** (`python --version`) para ejecutar `scripts/auditar_codigo.py`

### Compilación

```powershell
# Restaurar desde caché NuGet local y compilar sin advertencias
Set-Location C:\Users\victo\Documents\projects_github\strata-sql
dotnet restore --source "$env:USERPROFILE\.nuget\packages"
dotnet build --no-restore
```

### Ejecución

```powershell
# Ejecutar primer lote funcional (2 filas, reabrir y recuperar por clave)
dotnet run --no-build --project src/Strata.Cli -- demo-lote1

# Ejecutar escenario completo de aceptación (10.000 filas, B+ vs barrido, rollback, crash)
dotnet run --no-build --project src/Strata.Cli -- demo-aceite

# Ejecutar SQL en un archivo .strata persistente
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\mi_banco.strata "CREATE TABLE itens (id INT PRIMARY KEY, nome TEXT NOT NULL);"
dotnet run --no-build --project src/Strata.Cli -- executar-sql .\mi_banco.strata "EXPLAIN SELECT nome FROM itens WHERE id = 1;"

# Crear y validar un respaldo atómico SHA-256
dotnet run --no-build --project src/Strata.Cli -- backup .\mi_banco.strata .\backups
```

| Script / Comando | Propósito | Código de Salida Esperado |
|---|---|---|
| `scripts/demonstrar_strata.ps1` | Compilación, suite xUnit, pruebas CLI E2E y auditoría SLOC | `0` |
| `scripts/auditar_codigo.py` | Auditoría léxica por archivo, duplicados e inventario CSV | `0` |
| `strata demo-aceite` | Verificación automatizada de 10.000 filas y recuperación | `0` |

| Propiedad de Compilación | Valor | Efecto |
|---|---|---|
| `TargetFramework` | `net10.0` | Dirigido a .NET 10 |
| `LangVersion` | `14` | Habilita características de C# 14 |
| `Nullable` | `enable` | Seguridad estricta de referencias nulas |
| `TreatWarningsAsErrors` | `true` | Falla la compilación ante cualquier advertencia |

---

</details>

## 🧪 Pruebas Automatizadas

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

### Arquitectura de Pruebas

```mermaid
flowchart LR
    U["Suites Unitarias (xUnit)\nSlottedPage, B+ Tree, Lexer/Parser, MVCC, Locks"] --> I["Suites de Integración\nPageManager + WAL + Catálogo + BufferPool"]
    I --> E2E["Aceptación y CLI E2E\n10 mil filas, Índice vs Barrido, Rollback, Crash"]
    E2E --> PS["Ejecutor PowerShell\nscripts/demonstrar_strata.ps1"]
```

| Archivo de Suite | Enfoque | Escenarios Clave |
|---|---|---|
| `Batch1PersistenceTests.cs` | Persistencia inicial | Crear tabla, insertar 2 filas, reabrir, buscar clave, rechazar `ST0003`/`ST0004` |
| `Batch2WalAndRecoveryTests.cs` | WAL y recuperación | Desalojo LRU, tolerancia a cola truncada, rollback y crash pre/post commit |
| `Batch3BPlusTreeTests.cs` | Índice B+ | Comparación B+ vs barrido en 10.000 claves, rangos y recarga `.idx` |
| `Batch4SqlParserTests.cs` | Parser SQL | DDL, DML, `JOIN`, `GROUP BY`, `ORDER BY`, `LIMIT`, subconsulta `IN`, AST printer |
| `Batch5PlannerAndExecutorTests.cs` | Planificador y ejecutor | Joins, `COUNT`/`SUM`, subconsultas, `EXPLAIN` (`IndexSeek` vs `SeqScan`), `NOT NULL` |
| `Batch6BackupAndReplTests.cs` | Respaldo y REPL | Respaldo/restauración, rechazo adulterado (`ST0903`), comandos REPL |
| `Batch7AcceptanceE2ETests.cs` | Aceptación completa | 10.000 filas persistidas, `UPDATE`/`DELETE`, `ROLLBACK`, crash pre y post `COMMIT` |
| `Batch7StorageSubsystemsTests.cs` | Internos de disco | `FreeSpaceMap`, `SlottedPageCompactor`, `OverflowPageChain`, `PageHexInspector` |
| `Batch7WalLocksAndMvccTests.cs` | Concurrencia y WAL | `CheckpointManager`, `WalInspector`, deadlocks (`ST1401`), MVCC GC |
| `Batch7BufferAndIndexTests.cs` | Buffer e índices | `ClockReplacer`, `BufferPoolTelemetry`, `BPlusTreeIntegrityVerifier`, `RangeScanCursor` |
| `Batch7OptimizerAndConstraintsTests.cs` | Optimizador y reglas | Errores `PRIMARY KEY`/`UNIQUE`/`CHECK`, histogramas, plegado de constantes, CSV/JSON |
| `Batch7CliFullFlowTests.cs` | CLI E2E | `demo-aceite`, `executar-sql`, `backup`, `restaurar` y códigos de salida |
| `Batch8VolcanoAndSortTests.cs` | Motor físico | Pipeline Volcano, merge sort externo, sort-merge join, hash aggregate |
| `Batch8SecondaryAndCompositeIndexTests.cs` | Índices secundarios | Búsqueda por prefijo en texto y orden lexicográfico de claves compuestas |
| `Batch8SavepointWalAndIntegrityTests.cs` | Durabilidad adicional | `SavepointCoordinator`, `WalCompactor`, `DatabaseIntegrityChecker`, `PageCacheWarmer` |
| `Batch8OptimizerDiffAndJoinOrderTests.cs` | Comparación de planes | Estimador voraz de orden de joins y diff estructural de planes |
| `Batch8BatchScriptAndDiagnosticsTests.cs` | Scripts y sugerencias | Divisor/ejecutor `.sql`, sugerencias Levenshtein y atajos REPL |

### Ejecución de las Pruebas

```powershell
# Ejecutar toda la suite sin restaurar paquetes
dotnet test --no-restore

# Ejecutar verificación completa + CLI E2E + auditoría léxica
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/demonstrar_strata.ps1
```

---

</details>

## 📊 Métricas y Monitoreo

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

| Métrica | Valor Observado | Herramienta / Fuente |
|---|---|---|
| Archivos de Producción (`src/`) | 47 | `scripts/auditar_codigo.py` |
| Archivos de Pruebas (`tests/`) | 17 | `scripts/auditar_codigo.py` |
| Scripts (`scripts/`) | 2 | `scripts/auditar_codigo.py` |
| Total de Archivos Propios | 66 | `INVENTARIO_ARQUIVOS.csv` |
| Líneas Efectivas Combinadas (SLOC) | 8.600+ | `scripts/auditar_codigo.py` |
| Archivos Menores a 101 SLOC | 0 | `scripts/auditar_codigo.py` |
| Grupos Duplicados | 0 | `scripts/auditar_codigo.py` |
| Pruebas Automatizadas Aprobadas | 62 / 62 | `dotnet test --no-restore` |

| Señal en Ejecución | Proveedor | Salida |
|---|---|---|
| Tasa de Aciertos y Latencia Buffer | `BufferPoolTelemetry` | Hits, misses, %, promedios lectura/escritura en us |
| Salud del WAL | `WalInspector` | Monotonicidad LSN y lista de transacciones abiertas |
| Fragmentación de Páginas | `FreeSpaceMap` / `PageHexInspector` | % de ocupación no nula y candidatas a compactación |

```powershell
# Ejecutar auditoría léxica e inspeccionar integridad del archivo
python scripts/auditar_codigo.py
dotnet run --no-build --project src/Strata.Cli -- inspecionar .\mi_banco.strata
```

| Código de Salida | Constante | Significado |
|---|---|---|
| `0` | `Program.ExitOk` | Operación finalizada correctamente |
| `1` | `Program.ExitError` | Error de almacenamiento, SQL, restricción o integridad |
| `2` | `Program.ExitUsageError` | Argumentos inválidos o comando desconocido |
| `3` | `Program.ExitIoError` | Archivo inexistente o fallo de E/S |

---

</details>

## ⚠️ Limitaciones Conocidas

<details>
<summary>▶️ <strong>Haga clic para expandir / contraer esta sección</strong></summary>

> [!IMPORTANT]
> Aunque todas las funcionalidades relacionales centrales y criterios de aceptación están implementados y aprobados (`62/62`), la meta estricta de escala (`python scripts/auditar_codigo.py --estrito`) aún no ha sido alcanzada (`66 / 1.001` archivos).

| Categoría | Problema | Estado |
|---|---|---|
| Cuota de Escala | `auditar_codigo.py --estrito` exige 1.001 archivos propios `>= 101` SLOC (`66` implementados) | ⚠️ Abierto |
| Adaptación de Lenguaje | Implementado en C# 14 / .NET 10 por ausencia de `rustc`/`cargo` en Windows | ➕ Intencional |
| Alcance Gramática SQL | Ruta rápida por clave primaria única (`IndexSeekPlan`) vs índices secundarios por API | ⚠️ Abierto |
| Alteración DDL | `ALTER TABLE` / `DROP TABLE` aún no integrados en `SqlExecutor` | ⚠️ Abierto |
| Acceso Concurrente | Bloqueo exclusivo monoproceso (`FileShare.None`) sobre archivos `.strata` | ➕ Intencional |
| Atomicidad en Disco | Rechazo de versión/cabecera corrupta y respaldo SHA-256 verificados | ✅ Corregido |
| Calidad SLOC | Todos los archivos cumplen mínimo individual `>= 101` SLOC sin duplicados | ✅ Corregido |
| Escenario Aceptación | 10.000 filas, índice B+ vs barrido, rollback y crash recovery validados E2E | ✅ Corregido |

> [!TIP]
> El siguiente paso de mayor valor es continuar expandiendo los lotes modulares (Lote 9+) hasta alcanzar 1.001 archivos propios con `>= 101` SLOC y aprobar `python scripts/auditar_codigo.py --estrito`.

---

</details>

<div align="center">

---

### 🗄️ strata-sql

*Páginas durables, planes predecibles, cero suposiciones.*

![C# 14](https://img.shields.io/badge/C%23-14.0-239120?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square)
![xUnit](https://img.shields.io/badge/Pruebas-62%2F62-brightgreen?style=flat-square)
![Advertencias](https://img.shields.io/badge/Advertencias-0-success?style=flat-square)

<br/>

```
"Los registros recuerdan lo que la memoria olvida;
los índices convierten barridos enteros en pasos únicos."
```

</div>
