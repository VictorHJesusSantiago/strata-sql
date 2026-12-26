# Plano de Arquitetura e Entrega — `strata-sql`

## 1. Visão Geral e Adaptação de Ferramental
- **Objetivo**: Banco de dados relacional embarcado com armazenamento próprio em disco, índice B+, WAL, transações ACID, parser SQL, otimizador baseado em custos, console SQL e inspetor de planos.
- **Adaptação documentada**: O ambiente Windows não possui `rustc`/`cargo`; utiliza **.NET 10 (C# 14)** com `TreatWarningsAsErrors=true` e **Python 3.14** para o auditor léxico.

## 2. Arquitetura e Formato de Dados
- **Camada de Armazenamento (`Strata.Core/Storage`)**: Páginas fixas de 4.096 bytes (`STRT`, versão de formato, checksum, *slotted pages* para registros variáveis).
- **Catálogo (`Strata.Core/Catalog`)**: Metadados persistidos de tabelas, colunas, tipos (`INT`, `TEXT`, `REAL`, `BOOL`) e chaves primárias.
- **Buffer & WAL (`Strata.Core/Buffer`, `Strata.Core/Wal`)**: Buffer pool LRU/Clock, *write-ahead log* com LSN e recuperação ARIES-lite (redo/undo).
- **Índices (`Strata.Core/Index`)**: Árvore B+ em disco com busca exata e por faixa.
- **SQL & Otimizador (`Strata.Core/Sql`, `Strata.Core/Optimizer`)**: Lexer, parser SQL, joins, agregações, subconsultas, restrições, estatísticas, plano lógico/físico e inspetor de planos.
- **Interface (`Strata.Cli`)**: Console SQL em português do Brasil, ajuda contextual, códigos de saída e demonstração automatizada.

## 3. Tarefas Numeradas e Dependências
- **T1 (Lote 1 — Concluindo)**: Estrutura da solução, `PageManager`, `SlottedPage`, `SchemaCatalog`, `StrataDatabase`, CLI inicial, auditor léxico e testes do primeiro lote funcional (persistir tabela com 2 linhas, reabrir e recuperar por chave).
- **T2 (Lote 2)**: `BufferPoolManager`, `WriteAheadLog` (WAL), transações (`BEGIN`/`COMMIT`/`ROLLBACK`) e recuperação após falha.
- **T3 (Lote 3)**: Índice `BPlusTree` persistente e comparação busca indexada vs varredura.
- **T4 (Lote 4)**: Lexer e Parser SQL (`CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE`, `WHERE`, `JOIN`, `GROUP BY`, `EXPLAIN`).
- **T5 (Lote 5)**: Executor relacional, restrições (`PRIMARY KEY`, `NOT NULL`, `UNIQUE`, `CHECK`), estatísticas e otimizador com inspetor de planos.
- **T6 (Lote 6)**: Subconsultas, backup consistente, console SQL interativo PT-BR e critério de aceite de 10.000 linhas + crash recovery.
- **T7+**: Expansão modular contínua até `>= 1.001` arquivos próprios (`>= 101` SLOC cada) e `README.md`, `README_PT.md`, `README_ES.md`.

## 4. Matriz Requisito -> Código -> Testes -> Evidências
| Requisito | Código | Testes | Evidência |
|---|---|---|---|
| Páginas e slotted pages | `PageManager.cs`, `SlottedPage.cs` | `Batch1PersistenceTests.cs` | Lote 1 |
| Catálogo e persistência | `SchemaCatalog.cs`, `StrataDatabase.cs` | `Batch1PersistenceTests.cs` | Lote 1 |
| Auditoria de escala | `scripts/auditar_codigo.py` | `INVENTARIO_ARQUIVOS.csv` | Lote 1+ |
