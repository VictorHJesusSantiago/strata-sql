# Roteiro de demonstracao reproduzivel e bateria E2E do strata-sql (Windows PowerShell)
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$Raiz = Split-Path -Parent $PSScriptRoot
Push-Location $Raiz

function Invoke-StrataCliCheck {
    param(
        [string[]]$ArgsCli,
        [int]$CodigoEsperado,
        [string]$PadraoEsperado
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $linhas = & dotnet run --no-build --project src/Strata.Cli -- @ArgsCli 2>&1
        $codigo = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
    $texto = ($linhas | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
    if ($codigo -ne $CodigoEsperado) {
        throw "CLI 'strata $($ArgsCli -join ' ')' retornou $codigo (esperado $CodigoEsperado). Saida: $texto"
    }
    if (-not [string]::IsNullOrEmpty($PadraoEsperado) -and ($texto -notmatch $PadraoEsperado)) {
        throw "Saida de 'strata $($ArgsCli -join ' ')' nao conteve '$PadraoEsperado'. Saida: $texto"
    }
    Write-Host "[OK] strata $($ArgsCli -join ' ')" -ForegroundColor Green
}

try {
    $inicio = Get-Date
    Write-Host "=== 1. Restauracao Offline e Compilacao (.NET 10) ===" -ForegroundColor Cyan
    $localNuget = Join-Path $env:USERPROFILE ".nuget\packages"
    if (Test-Path $localNuget) {
        dotnet restore --source $localNuget | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Falha na restauracao offline." }
    }
    dotnet build --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Falha na compilacao." }

    Write-Host "`n=== 2. Suite Automatizada de Testes (Unitarios, Integracao e E2E) ===" -ForegroundColor Cyan
    dotnet test --no-build
    if ($LASTEXITCODE -ne 0) { throw "Falha na suite de testes." }

    Write-Host "`n=== 3. Validacao de Subcomandos CLI e Codigos de Saida ===" -ForegroundColor Cyan
    Invoke-StrataCliCheck -ArgsCli @("ajuda") -CodigoEsperado 0 -PadraoEsperado "strata-sql"
    Invoke-StrataCliCheck -ArgsCli @("--help") -CodigoEsperado 0 -PadraoEsperado "inspecionar"
    Invoke-StrataCliCheck -ArgsCli @("versao") -CodigoEsperado 0 -PadraoEsperado "strata-sql"
    Invoke-StrataCliCheck -ArgsCli @("demo-lote1") -CodigoEsperado 0 -PadraoEsperado "Registro id=2 recuperado"
    Invoke-StrataCliCheck -ArgsCli @("demo-aceite") -CodigoEsperado 0 -PadraoEsperado "10.000 linhas persistidas"
    Invoke-StrataCliCheck -ArgsCli @("comando-invalido") -CodigoEsperado 2 -PadraoEsperado "desconhecido"
    Invoke-StrataCliCheck -ArgsCli @("inspecionar") -CodigoEsperado 2 -PadraoEsperado "Uso:"
    Invoke-StrataCliCheck -ArgsCli @("inspecionar", "arquivo_inexistente.strata") -CodigoEsperado 3 -PadraoEsperado "encontrado"

    $tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("strata_demo_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
    try {
        $dbFile = Join-Path $tmpDir "demo.strata"
        $corrompidoFile = Join-Path $tmpDir "corrompido.strata"
        [System.IO.File]::WriteAllBytes($corrompidoFile, (New-Object byte[] 4096))

        Invoke-StrataCliCheck -ArgsCli @("demo-lote1", $dbFile) -CodigoEsperado 0 -PadraoEsperado "Banco reaberto"
        if (-not (Test-Path $dbFile)) {
            throw "Arquivo persistido esperado em $dbFile nao foi criado."
        }
        $tamanho = (Get-Item $dbFile).Length
        if ($tamanho -lt 8192) {
            throw "Tamanho de banco invalido: $tamanho bytes."
        }
        Write-Host "[OK] Banco persistido em disco ($tamanho bytes)" -ForegroundColor Green

        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $dbFile) -CodigoEsperado 0 -PadraoEsperado "usuarios"
        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $corrompidoFile) -CodigoEsperado 1 -PadraoEsperado "ST0003"

        $copiaBackup = Join-Path $tmpDir "demo.bak.strata"
        Copy-Item $dbFile $copiaBackup
        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $copiaBackup) -CodigoEsperado 0 -PadraoEsperado "Tabelas no cat"

        $versaoErrada = Join-Path $tmpDir "versao_errada.strata"
        $bytes = [System.IO.File]::ReadAllBytes($dbFile)
        $bytes[4] = 99
        [System.IO.File]::WriteAllBytes($versaoErrada, $bytes)
        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $versaoErrada) -CodigoEsperado 1 -PadraoEsperado "ST0004"

        $truncado = Join-Path $tmpDir "truncado.strata"
        [System.IO.File]::WriteAllBytes($truncado, (New-Object byte[] 512))
        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $truncado) -CodigoEsperado 1 -PadraoEsperado "ST0002"

        $vazioDb = Join-Path $tmpDir "vazio.strata"
        Invoke-StrataCliCheck -ArgsCli @("demo-lote1", $vazioDb) -CodigoEsperado 0 -PadraoEsperado "2, Bruno"
        $tamanhoNovo = (Get-Item $vazioDb).Length
        if ($tamanhoNovo -lt 8192) {
            throw "Arquivo $vazioDb menor que o minimo de 2 paginas."
        }
        Invoke-StrataCliCheck -ArgsCli @("inspecionar", $vazioDb) -CodigoEsperado 0 -PadraoEsperado "usuarios"

        $cliSqlDb = Join-Path $tmpDir "cli_e2e.strata"
        $cliBakDir = Join-Path $tmpDir "cli_bak"
        Invoke-StrataCliCheck -ArgsCli @("executar-sql", $cliSqlDb, "CREATE TABLE t (id INT PRIMARY KEY, v INT NOT NULL);") -CodigoEsperado 0 -PadraoEsperado "criada"
        Invoke-StrataCliCheck -ArgsCli @("executar-sql", $cliSqlDb, "INSERT INTO t VALUES (1, 42);") -CodigoEsperado 0 -PadraoEsperado "1 linha"
        Invoke-StrataCliCheck -ArgsCli @("executar-sql", $cliSqlDb, "SELECT v FROM t WHERE id = 1;") -CodigoEsperado 0 -PadraoEsperado "42"
        Invoke-StrataCliCheck -ArgsCli @("backup", $cliSqlDb, $cliBakDir) -CodigoEsperado 0 -PadraoEsperado "Backup criado"
    } finally {
        if (Test-Path $tmpDir) {
            Remove-Item -Recurse -Force $tmpDir
        }
    }

    Write-Host "`n=== 4. Auditor Lexico Reproduzivel ===" -ForegroundColor Cyan
    python scripts/auditar_codigo.py
    if ($LASTEXITCODE -ne 0) { throw "Falha na auditoria de codigo." }

    $fim = Get-Date
    $duracao = [math]::Round(($fim - $inicio).TotalSeconds, 2)
    Write-Host "`nDemonstracao completa do strata-sql concluida em ${duracao}s!" -ForegroundColor Green
} finally {
    Pop-Location
}
