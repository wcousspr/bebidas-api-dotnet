# Windows PowerShell 5.1. Run under a SQL principal with SELECT only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SourceDatabase,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [switch] $LocalRehearsal
)

$ErrorActionPreference = 'Stop'
$source = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:CDB_EXPORT_SQLSERVER)
if ($source.InitialCatalog -cne $SourceDatabase -or !$source.Encrypt -or
    $source.AttachDBFilename -or $source.FailoverPartner) {
    throw 'Confirme o banco de origem e use uma conexão criptografada.'
}
if ($LocalRehearsal) {
    if ($source.DataSource -notmatch '\Atcp:127\.0\.0\.1,[0-9]{1,5}\z') {
        throw 'O ensaio aceita somente SQL Server em loopback.'
    }
} elseif ($source.TrustServerCertificate -or
    $source.DataSource -notmatch '\A(?:tcp:)?[a-z0-9-]+\.database\.windows\.net(?:,1433)?\z') {
    throw 'A exportação do Azure SQL exige validação do certificado.'
}
# Connect to the primary. Source write protection comes from the SQL principal.
$source['ApplicationIntent'] = 'ReadWrite'
$source['Enlist'] = $false
$source['Persist Security Info'] = $false

$directory = [IO.Path]::GetFullPath($OutputDirectory)
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
if ($directory.TrimEnd('\', '/').Equals($repository.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase) -or
    $directory.StartsWith($repository, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $directory)) {
    throw 'Informe um diretório novo e protegido, fora do repositório.'
}
$null = New-Item -ItemType Directory -Path $directory

$tables = [ordered]@{
    AspNetRoles = 'Id,Name,NormalizedName,ConcurrencyStamp'
    AspNetUsers = 'Id,UserName,NormalizedUserName,Email,NormalizedEmail,EmailConfirmed,PasswordHash,SecurityStamp,ConcurrencyStamp,PhoneNumber,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnd,LockoutEnabled,AccessFailedCount'
    AspNetRoleClaims = 'Id,RoleId,ClaimType,ClaimValue'
    AspNetUserClaims = 'Id,UserId,ClaimType,ClaimValue'
    AspNetUserLogins = 'LoginProvider,ProviderKey,ProviderDisplayName,UserId'
    AspNetUserRoles = 'UserId,RoleId'
    AspNetUserTokens = 'UserId,LoginProvider,Name,Value'
    Categorias = 'Id,Name'
    Bebidas = 'Id,Name,Description,Price,Quantity,CategoryId,ImageUrl,ImagePublicId'
    CatalogIdempotency = 'UserId,Operation,Key,RequestHash,HashVersion,StatusCode,ResponseBody,LocationPath,ResourceIdsJson,ConfirmedAtUtc,ExpiresAtUtc'
}
$identityTables = @('AspNetRoleClaims', 'AspNetUserClaims', 'Categorias', 'Bebidas')
$culture = [Globalization.CultureInfo]::InvariantCulture
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function ConvertTo-CsvField($value) {
    if ($value -is [DBNull]) { return '\N' }
    if ($value -is [byte[]]) { $text = '\x' + [BitConverter]::ToString($value).Replace('-', '') }
    elseif ($value -is [DateTimeOffset]) { $text = $value.ToUniversalTime().ToString('o', $culture) }
    elseif ($value -is [IFormattable]) { $text = $value.ToString($null, $culture) }
    else { $text = [string]$value }
    if ($text.Contains([char]0)) { throw 'Foi encontrado texto com NUL, que exige reconciliação antes da importação.' }
    return '"' + $text.Replace('"', '""') + '"'
}

function Get-IdentityMetadata($transaction) {
    $command = $transaction.Connection.CreateCommand()
    $command.Transaction = $transaction
    $command.CommandText = @'
SELECT t.name, i.system_type_id, CONVERT(bigint, i.seed_value),
       CONVERT(bigint, i.increment_value), CONVERT(bigint, i.last_value),
       CONVERT(bigint, IDENT_CURRENT(QUOTENAME(s.name) + '.' + QUOTENAME(t.name)))
FROM sys.identity_columns i
JOIN sys.tables t ON t.object_id = i.object_id
JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = 'dbo' AND i.name = 'Id'
  AND t.name IN ('AspNetRoleClaims', 'AspNetUserClaims', 'Categorias', 'Bebidas');
'@
    $reader = $null
    try {
        $reader = $command.ExecuteReader()
        $result = @{}
        while ($reader.Read()) {
            if ($reader.GetByte(1) -ne 56 -or $reader.GetInt64(3) -le 0 -or $reader.IsDBNull(5)) {
                throw 'A identidade deve ser do tipo int, crescente e visível ao exportador.'
            }
            $lastGenerated = $null
            if (!$reader.IsDBNull(4)) { $lastGenerated = $reader.GetInt64(4) }
            $result[$reader.GetString(0)] = [ordered]@{
                Seed = $reader.GetInt64(2)
                Increment = $reader.GetInt64(3)
                LastGenerated = $lastGenerated
                Current = $reader.GetInt64(5)
            }
        }
        if ($result.Count -ne $identityTables.Count) { throw 'Metadados de identidade incompletos.' }
        return $result
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $command.Dispose()
    }
}

function Add-HistoricalId($history, [string] $table, $id) {
    if (($id -isnot [int] -and $id -isnot [long]) -or $id -le 0 -or $id -gt [int]::MaxValue) {
        throw 'Referência histórica inválida.'
    }
    $history[$table] = [Math]::Max([long]$history[$table], [long]$id)
}

function Read-ReceiptHistory($reader, $history) {
    switch ($reader.GetInt16(1)) {
        1 { $table = 'Bebidas' }
        2 { $table = 'Categorias' }
        3 { $table = 'Bebidas' }
        default { throw 'Operação de idempotência desconhecida.' }
    }
    $batch = $reader.GetInt16(1) -eq 3
    $hasIds = $false
    if (!$reader.IsDBNull(8)) {
        $json = $reader.GetString(8).Trim()
        if (!$json.StartsWith('[')) { throw 'Referências históricas devem ser uma lista.' }
        $ids = (ConvertFrom-Json -InputObject ('{"items":' + $json + '}')).items
        if ($ids.Count -eq 0 -or (!$batch -and $ids.Count -ne 1)) { throw 'Contagem de referências inválida.' }
        foreach ($id in $ids) { Add-HistoricalId $history $table $id }
        $hasIds = $true
    }
    if (!$reader.IsDBNull(6)) {
        $json = $reader.GetString(6).Trim()
        if (($batch -and !$json.StartsWith('[')) -or (!$batch -and !$json.StartsWith('{'))) {
            throw 'Formato de snapshot de idempotência inesperado.'
        }
        $items = (ConvertFrom-Json -InputObject ('{"items":' + $json + '}')).items
        if (@($items).Count -eq 0) { throw 'Snapshot de idempotência sem itens.' }
        foreach ($item in $items) {
            Add-HistoricalId $history $table $item.id
            if ($table -eq 'Bebidas' -and $null -ne $item.categoryId) {
                Add-HistoricalId $history 'Categorias' $item.categoryId
            }
        }
        $hasIds = $true
    }
    if (!$reader.IsDBNull(7) -and !$batch) {
        $location = $reader.GetString(7)
        $route = if ($table -eq 'Bebidas') { 'bebidas' } else { 'categorias' }
        if ($location -imatch ('\A/api/' + $route + '/([0-9]{1,10})\z')) {
            Add-HistoricalId $history $table ([long]$Matches[1])
            $hasIds = $true
        }
    }
    return $hasIds
}

$connection = [System.Data.SqlClient.SqlConnection]::new($source.ConnectionString)
$phase = 'conexão'
try {
    $connection.Open()
    if ($connection.Database -cne $SourceDatabase) { throw 'Banco efetivo divergente.' }
    $phase = 'verificação do isolamento SNAPSHOT'
    $snapshotCheck = $connection.CreateCommand()
    try {
        $snapshotCheck.CommandText = 'SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID();'
        if ([int]$snapshotCheck.ExecuteScalar() -ne 1) { throw 'Isolamento SNAPSHOT indisponível na origem.' }
    } finally { $snapshotCheck.Dispose() }
    $transaction = $connection.BeginTransaction([Data.IsolationLevel]::Snapshot)
    try {
        $counts = [ordered]@{}
        $live = @{}
        $history = @{ Bebidas = 0L; Categorias = 0L }
        $unreferenced = @{ Bebidas = 0L; Categorias = 0L }
        $phase = 'metadados iniciais das identidades'
        $identities = Get-IdentityMetadata $transaction
        foreach ($table in $tables.Keys) {
            $phase = $table
            $columns = $tables[$table].Split(',')
            $projection = ($columns | ForEach-Object { "[$_]" }) -join ','
            $command = $connection.CreateCommand()
            $command.Transaction = $transaction
            $command.CommandTimeout = 120
            $command.CommandText = "SELECT $projection FROM [dbo].[$table];"
            $reader = $command.ExecuteReader()
            try {
                $writer = [IO.StreamWriter]::new((Join-Path $directory "$table.csv"), $false, $utf8)
                try {
                    [long]$count = 0
                    while ($reader.Read()) {
                        if ($identities.ContainsKey($table)) {
                            $id = [long]$reader.GetInt32(0)
                            if (!$live.ContainsKey($table) -or $id -gt $live[$table]) { $live[$table] = $id }
                        } elseif ($table -eq 'CatalogIdempotency' -and !(Read-ReceiptHistory $reader $history)) {
                            $resource = if ($reader.GetInt16(1) -eq 2) { 'Categorias' } else { 'Bebidas' }
                            $unreferenced[$resource]++
                        }
                        $fields = for ($i = 0; $i -lt $columns.Count; $i++) { ConvertTo-CsvField ($reader.GetValue($i)) }
                        $writer.WriteLine(($fields -join ','))
                        $count++
                    }
                    $counts[$table] = $count
                } finally { $writer.Dispose() }
            } finally { $reader.Dispose(); $command.Dispose() }
        }
        $phase = 'cálculo dos próximos IDs'
        $finalIdentities = Get-IdentityMetadata $transaction
        $sequences = [ordered]@{}
        foreach ($table in $identityTables) {
            $identity = $identities[$table]
            if (($identity | ConvertTo-Json -Compress) -cne ($finalIdentities[$table] | ConvertTo-Json -Compress)) {
                throw 'A identidade mudou durante a captura. Suspenda as escritas e repita.'
            }
            $sourceNext = $identity.Seed
            if ($null -ne $identity.LastGenerated -or $identity.Current -ne $identity.Seed) {
                $sourceNext = [Math]::Max([long]$identity.LastGenerated, [long]$identity.Current) + $identity.Increment
            }
            $next = [Math]::Max(1L, [long]$sourceNext)
            if ($live.ContainsKey($table)) { $next = [Math]::Max($next, $live[$table] + 1L) }
            if ($history.ContainsKey($table)) { $next = [Math]::Max($next, $history[$table] + 1L) }
            if ($next -gt [int]::MaxValue) { throw 'Identidade esgotada para integer no PostgreSQL.' }
            $sequences[$table] = [ordered]@{
                Seed = $identity.Seed
                Increment = $identity.Increment
                LastGenerated = $identity.LastGenerated
                Current = $identity.Current
                HighestLiveId = $live[$table]
                HighestHistoricalId = $history[$table]
                SourceNextId = $sourceNext
                ReceiptsWithoutResourceIds = [long]$unreferenced[$table]
                NextId = $next
            }
        }
        $transaction.Commit()
    } finally { $transaction.Dispose() }

    $phase = 'manifesto'
    $sql = [Collections.Generic.List[string]]::new()
    $sql.AddRange([string[]]@(
        '\set ON_ERROR_STOP on',
        "SELECT current_database() = :'target_db' AND session_user = :'target_role' AS target_ok \gset",
        '\if :target_ok',
        'BEGIN;',
        "SET LOCAL lock_timeout = '10s';",
        'DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = ''20261209183435_InitialPostgreSql'') THEN RAISE EXCEPTION ''Initial PostgreSQL migration required''; END IF; END $$;'
    ))
    foreach ($table in $tables.Keys) {
        $relation = 'catalog."' + $table + '"'
        $sql.Add("LOCK TABLE $relation IN ACCESS EXCLUSIVE MODE;")
        $sql.Add(('DO $$ BEGIN IF EXISTS (SELECT 1 FROM {0}) THEN RAISE EXCEPTION ''Destination must be empty: {1}''; END IF; END $$;' -f $relation, $table))
    }
    foreach ($table in $tables.Keys) {
        $relation = 'catalog."' + $table + '"'
        $columns = ($tables[$table].Split(',') | ForEach-Object { '"' + $_ + '"' }) -join ','
        $sql.Add(('\copy {0} ({1}) FROM ''{2}.csv'' WITH (FORMAT csv, NULL ''\N'', ENCODING ''UTF8'')' -f $relation, $columns, $table))
        $sql.Add(('DO $$ BEGIN IF (SELECT count(*) FROM {0}) <> {1} THEN RAISE EXCEPTION ''Row count mismatch: {2}''; END IF; END $$;' -f $relation, $counts[$table], $table))
        if ($table -in $identityTables) {
            $sql.Add(('ALTER TABLE {0} ALTER COLUMN "Id" RESTART WITH {1};' -f $relation, $sequences[$table].NextId))
        }
    }
    $sql.AddRange([string[]]@(
        'COMMIT;',
        '\else',
        'DO $$ BEGIN RAISE EXCEPTION ''Unexpected PostgreSQL database or session role''; END $$;',
        '\endif'
    ))
    [IO.File]::WriteAllLines((Join-Path $directory 'import.sql'), $sql, $utf8)
    $counts | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'counts.json') -Encoding ASCII
    $manifest = [ordered]@{
        Version = 2
        CapturedAtUtc = [DateTime]::UtcNow.ToString('o', $culture)
        Counts = $counts
        Sequences = $sequences
    }
    [IO.File]::WriteAllText((Join-Path $directory 'manifest.json'), ($manifest | ConvertTo-Json -Depth 5), $utf8)
    Write-Output 'Exportação concluída. Proteja os arquivos CSV como dados de produção.'
} catch {
    $failure = $_.Exception
    while ($failure.InnerException) { $failure = $failure.InnerException }
    $code = if ($failure -is [System.Data.SqlClient.SqlException]) { " SQL Server $($failure.Number)." } else { " $($failure.GetType().Name)." }
    throw "Falha na fase $phase.$code Não use o diretório incompleto."
} finally { $connection.Dispose() }
