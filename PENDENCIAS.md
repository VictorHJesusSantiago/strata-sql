# Pendências — `strata-sql`

1. **Meta obrigatória de escala (`>= 1.001` arquivos próprios com `>= 101` SLOC cada e `>= 101.101` SLOC combinadas)**:
   - Todos os requisitos funcionais e o critério de aceite (10.000 linhas, índice B+ vs varredura, rollback, interrupção antes/depois do commit e reabertura) já estão implementados e testados em `66` arquivos próprios (`0` abaixo de 101 SLOC, `0` duplicatas).
   - Para atingir `python scripts/auditar_codigo.py --estrito` sem violar o teto de 25 arquivos por lote nem usar cópias/fragmentação artificial, ainda faltam **935** arquivos próprios (~38 lotes adicionais) expandindo recursos reais do domínio (catálogo multi-schema, views materializadas, triggers, particionamento, compressão de páginas, planos vetorizados, cliente/protocolo e suítes de testes).
2. **Atualização final dos contadores nos READMEs**: Atualizar as badges numéricas em `README.md`, `README_PT.md` e `README_ES.md` após concluir a meta de escala.
