# Decisões Técnicas — `strata-sql`

1. **Adaptação de linguagem (`C# 14 / .NET 10`)**: `rustc` e `cargo` ausentes no host Windows; adotou-se .NET 10 com `TreatWarningsAsErrors=true` e `Nullable=enable`, além de Python 3.14 para auditoria léxica.
2. **Formato binário versionado em disco**: Páginas fixas de `4.096` bytes iniciando em magic `STRT`, versão explícita `v1` e checksum FNV-1a para rejeitar arquivos corrompidos (`ST0005`) ou versões incompatíveis (`ST0004`).
3. **Write-Ahead Log tolerante a falha na cauda**: Registros encadeados com comprimento + FNV-1a ignoram gravações parciais no fim do log durante `Recover`.
4. **Backup atômico com manifesto SHA-256**: Gravação em arquivo temporário + movimentação atômica + manifesto JSON impedindo perda do banco original em quedas durante backup/restauração.
