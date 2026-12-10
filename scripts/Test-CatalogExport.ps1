# Windows PowerShell 5.1. Use fresh, disposable databases already migrated by each backend.
[CmdletBinding()]
param([Parameter(Mandatory)] [ValidatePattern('^cdb-cut-[a-f0-9]{8}-pg$')] [string] $PostgresContainer)

$ErrorActionPreference = 'Stop'
$admin = [Data.SqlClient.SqlConnectionStringBuilder]::new($env:CDB_CUTOVER_TEST_SQL)
if ($admin.DataSource -notmatch '\Atcp:127\.0\.0\.1,[0-9]{1,5}\z' -or $admin.InitialCatalog -cne 'cut_origin') {
    throw 'O teste requer SQL Server descartável em loopback e banco cut_origin.'
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('cdb-export-test-' + [guid]::NewGuid().ToString('N'))
$containerPath = '/tmp/' + [IO.Path]::GetFileName($root)
$null = New-Item -ItemType Directory -Path $root
$timer = [Diagnostics.Stopwatch]::StartNew()

function Report($name) {
    Write-Output ('{0}: {1} ms' -f $name, $timer.ElapsedMilliseconds)
    $timer.Restart()
}

function Sql($connectionString, $query) {
    $db = [Data.SqlClient.SqlConnection]::new($connectionString)
    try {
        $db.Open()
        $cmd = $db.CreateCommand()
        try {
            $cmd.CommandText = $query
            return $cmd.ExecuteScalar()
        } finally { $cmd.Dispose() }
    } finally { $db.Dispose() }
}

function Pg([string] $query) {
    $value = $query | docker exec -i $PostgresContainer psql -X -Atq -v ON_ERROR_STOP=1 -U postgres -d postgres
    if ($LASTEXITCODE) { throw 'Comando PostgreSQL de teste falhou.' }
    return $value
}

function Import([string] $name, [bool] $expectSuccess) {
    $ErrorActionPreference = 'Continue'
    docker exec -w $containerPath $PostgresContainer psql -X -q -v ON_ERROR_STOP=1 -v target_db=postgres -v target_role=postgres -U postgres -d postgres -f $name 2>$null | Out-Null
    if (($LASTEXITCODE -eq 0) -ne $expectSuccess) { throw 'Resultado inesperado da carga.' }
}

$savedExport = $env:CDB_EXPORT_SQLSERVER
try {
    if ((Sql $admin.ConnectionString 'SELECT COUNT(*) FROM dbo.AspNetUsers;') -ne 0 -or
        (Pg 'SELECT count(*) FROM catalog."Categorias";') -ne '0') { throw 'Use bancos descartáveis vazios.' }
    $master = [Data.SqlClient.SqlConnectionStringBuilder]::new($admin.ConnectionString)
    $master['Initial Catalog'] = 'master'
    $password = 'Cdb_' + [guid]::NewGuid().ToString('N') + '!7'
    $null = Sql $master.ConnectionString "CREATE LOGIN cdb_fixture_export WITH PASSWORD = '$password';"
    $null = Sql $admin.ConnectionString @'
CREATE USER cdb_fixture_export FOR LOGIN cdb_fixture_export;
GRANT SELECT ON dbo.AspNetRoles TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetUsers TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetRoleClaims TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetUserClaims TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetUserLogins TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetUserRoles TO cdb_fixture_export;
GRANT SELECT ON dbo.AspNetUserTokens TO cdb_fixture_export;
GRANT SELECT ON dbo.Categorias TO cdb_fixture_export;
GRANT SELECT ON dbo.Bebidas TO cdb_fixture_export;
GRANT SELECT ON dbo.CatalogIdempotency TO cdb_fixture_export;
INSERT dbo.AspNetRoles(Id,Name,NormalizedName,ConcurrencyStamp) VALUES
 ('fixture-admin','Admin','ADMIN','fixture-role-stamp'),('fixture-user','User','USER','fixture-role-stamp');
INSERT dbo.AspNetUsers(Id,UserName,NormalizedUserName,Email,NormalizedEmail,EmailConfirmed,PasswordHash,SecurityStamp,ConcurrencyStamp,
 PhoneNumber,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnd,LockoutEnabled,AccessFailedCount)
VALUES ('fixture-account','fixture','FIXTURE','fixture@example.invalid','FIXTURE@EXAMPLE.INVALID',1,
 'fixture-hash','fixture-security','fixture-concurrency',NULL,0,0,NULL,1,0);
INSERT dbo.AspNetUserRoles(UserId,RoleId) VALUES ('fixture-account','fixture-admin');
INSERT dbo.AspNetUserLogins(LoginProvider,ProviderKey,ProviderDisplayName,UserId)
VALUES ('fixture','key','fixture display','fixture-account');
INSERT dbo.AspNetUserTokens(UserId,LoginProvider,Name,Value) VALUES ('fixture-account','fixture','token','synthetic');
ALTER TABLE dbo.AspNetUserClaims DROP CONSTRAINT PK_AspNetUserClaims;
ALTER TABLE dbo.AspNetUserClaims DROP COLUMN Id;
ALTER TABLE dbo.AspNetUserClaims ADD Id int IDENTITY(7,3) NOT NULL;
ALTER TABLE dbo.AspNetUserClaims ADD CONSTRAINT PK_AspNetUserClaims PRIMARY KEY(Id);
INSERT dbo.AspNetUserClaims(UserId,ClaimType,ClaimValue) VALUES ('fixture-account','fixture','deleted');
BEGIN TRANSACTION;
INSERT dbo.AspNetUserClaims(UserId,ClaimType,ClaimValue) VALUES ('fixture-account','fixture','rolled back');
ROLLBACK;
DELETE dbo.AspNetUserClaims;
INSERT dbo.Categorias(Name) VALUES (N'Categoria de ensaio'),(N'Excluída');
DELETE dbo.Categorias WHERE Id=2;
BEGIN TRANSACTION;
INSERT dbo.Categorias(Name) VALUES ('rolled back');
ROLLBACK;
INSERT dbo.Categorias(Name) VALUES ('Lacuna');
INSERT dbo.Bebidas(Name,Description,Price,Quantity,CategoryId,ImageUrl,ImagePublicId) VALUES
 (N'Água',N'vírgula, "aspas"',12.34,4,1,'https://example.invalid/asset','fixture/asset'),
 ('removed',NULL,1.00,0,1,NULL,NULL);
DELETE dbo.Bebidas WHERE Id=2;
INSERT dbo.CatalogIdempotency(UserId,Operation,[Key],RequestHash,HashVersion,StatusCode,ResponseBody,LocationPath,
 ResourceIdsJson,ConfirmedAtUtc,ExpiresAtUtc)
VALUES
 ('fixture-account',2,NEWID(),CONVERT(binary(32),1),1,NULL,NULL,NULL,'[120]','2025-01-01T00:00:00+00:00','2025-01-03T00:00:00+00:00'),
 ('fixture-account',1,NEWID(),CONVERT(binary(32),2),1,NULL,NULL,NULL,'[160]','2025-01-01T00:00:00+00:00','2025-01-03T00:00:00+00:00'),
 ('fixture-account',3,NEWID(),CONVERT(binary(32),3),1,NULL,NULL,NULL,'[180,190]','2025-01-01T00:00:00+00:00','2025-01-03T00:00:00+00:00'),
 ('fixture-account',3,NEWID(),CONVERT(binary(32),4),1,201,N'[{"id":200},{"id":210,"categoryId":130}]',NULL,NULL,'2098-12-30T00:00:00+00:00','2099-01-01T00:00:00+00:00'),
 ('fixture-account',3,NEWID(),CONVERT(binary(32),5),1,NULL,NULL,NULL,NULL,'2025-01-01T00:00:00+00:00','2025-01-03T00:00:00+00:00');
'@
    Report 'Preparação do snapshot SQL Server'
    $export = [Data.SqlClient.SqlConnectionStringBuilder]::new($admin.ConnectionString)
    $export['User ID'] = 'cdb_fixture_export'
    $export['Password'] = $password
    $env:CDB_EXPORT_SQLSERVER = $export.ConnectionString
    if ((Sql $export.ConnectionString "SELECT HAS_PERMS_BY_NAME('dbo.Categorias','OBJECT','INSERT');") -ne 0) {
        throw 'O exportador de teste deve usar somente leitura.'
    }
    $snapshot = Join-Path $root 'snapshot'
    & (Join-Path $PSScriptRoot 'Export-SqlServerCatalog.ps1') -SourceDatabase cut_origin -OutputDirectory $snapshot -LocalRehearsal
    $manifest = Get-Content -LiteralPath (Join-Path $snapshot 'manifest.json') -Raw | ConvertFrom-Json
    $expected = [ordered]@{ AspNetRoleClaims = 1; AspNetUserClaims = 13; Categorias = 131; Bebidas = 211 }
    foreach ($table in $expected.Keys) {
        if ($manifest.Sequences.$table.NextId -ne $expected[$table]) { throw "NextId incorreto em $table." }
    }
    if ($null -ne $manifest.Sequences.AspNetRoleClaims.LastGenerated -or
        $manifest.Sequences.AspNetUserClaims.LastGenerated -ne 10 -or
        $manifest.Sequences.AspNetUserClaims.Seed -ne 7 -or $manifest.Sequences.AspNetUserClaims.Increment -ne 3 -or
        $manifest.Sequences.Categorias.HighestLiveId -ne 4 -or
        $manifest.Sequences.Bebidas.ReceiptsWithoutResourceIds -ne 1) { throw 'Evidência de identidades incorreta.' }
    Report 'Exportação e conferência do manifesto'

    $tables = $manifest.Counts.PSObject.Properties.Name
    $relations = ($tables | ForEach-Object { 'catalog."' + $_ + '"' }) -join ', '
    $utf8 = [Text.UTF8Encoding]::new($false)
    $importPath = Join-Path $snapshot 'import.sql'
    $original = [IO.File]::ReadAllText($importPath)
    $replacement = $original.Replace('SET LOCAL lock_timeout = ''10s'';', "SET LOCAL lock_timeout = '10s';`nTRUNCATE TABLE $relations;")
    [IO.File]::WriteAllText((Join-Path $snapshot 'replace.sql'), $replacement, $utf8)
    [IO.File]::WriteAllText((Join-Path $snapshot 'failure.sql'), $replacement.Replace('COMMIT;', "SELECT 1/0;`nCOMMIT;"), $utf8)
    $comparison = @('BEGIN;')
    foreach ($copy in [regex]::Matches($original, '(?m)^\\copy (catalog\."(\w+)") \(([^)]+)\) ([^\r\n]+)')) {
        $relation = $copy.Groups[1].Value
        $staging = 'expected_' + $copy.Groups[2].Value
        $columns = $copy.Groups[3].Value
        $comparison += "CREATE TEMP TABLE $staging AS SELECT $columns FROM $relation WITH NO DATA;"
        $comparison += ('\copy {0} ({1}) {2}' -f $staging, $columns, $copy.Groups[4].Value)
        $comparison += ('DO $$ BEGIN IF EXISTS ((SELECT {0} FROM {1} EXCEPT ALL SELECT {0} FROM {2}) UNION ALL (SELECT {0} FROM {2} EXCEPT ALL SELECT {0} FROM {1})) THEN RAISE EXCEPTION ''Snapshot differs''; END IF; END $$;' -f $columns, $relation, $staging)
    }
    if ($comparison.Count -ne 1 + 3 * $tables.Count) { throw 'Verificação incompleta das tabelas.' }
    [IO.File]::WriteAllLines((Join-Path $snapshot 'verify.sql'), [string[]]($comparison + 'ROLLBACK;'), $utf8)
    $null = Pg 'INSERT INTO catalog."Categorias" ("Id","Name") VALUES (900,''ensaio''); ALTER TABLE catalog."Categorias" ALTER COLUMN "Id" RESTART WITH 77;'
    $migration = Pg 'SELECT "MigrationId" || '':'' || "ProductVersion" FROM public."__EFMigrationsHistory";'
    docker cp $snapshot "${PostgresContainer}:$containerPath"
    if ($LASTEXITCODE) { throw 'Cópia de fixtures falhou.' }
    Report 'Preparação do destino com dados fictícios'

    Import 'import.sql' $false
    Import 'failure.sql' $false
    $restored = Pg 'SELECT "Id" FROM catalog."Categorias"; SELECT last_value || '':'' || is_called FROM catalog."Categorias_Id_seq";'
    if (($restored -join ',') -ne '900,77:false') { throw 'Rollback não preservou linha e sequência do ensaio.' }
    Report 'Recusa sem limpeza e rollback após os quatro RESTART'

    Import 'replace.sql' $true
    Import 'verify.sql' $true
    foreach ($table in $tables) {
        if ([long](Pg ('SELECT count(*) FROM catalog."{0}";' -f $table)) -ne [long]$manifest.Counts.$table) {
            throw "Contagem divergente em $table."
        }
    }
    $values = Pg @'
SELECT "Id" || ':' || "Name" FROM catalog."Categorias" ORDER BY "Id";
SELECT concat_ws(':',"Id","Name","Description","Price","Quantity","CategoryId","ImageUrl","ImagePublicId") FROM catalog."Bebidas";
SELECT concat_ws(':',"PasswordHash","SecurityStamp","ConcurrencyStamp","EmailConfirmed") FROM catalog."AspNetUsers";
SELECT count(*) FROM catalog."CatalogIdempotency" WHERE "StatusCode" IS NULL;
SELECT count(*) FROM catalog."CatalogIdempotency" WHERE "ResourceIdsJson"='[180,190]' OR "ResponseBody"='[{"id":200},{"id":210,"categoryId":130}]';
'@
    if (($values -join '|') -cne '1:Categoria de ensaio|4:Lacuna|1:Água:vírgula, "aspas":12.34:4:1:https://example.invalid/asset:fixture/asset|fixture-hash:fixture-security:fixture-concurrency:t|4|2' -and
        ($values -join '|') -cne '1:Categoria de ensaio|4:Lacuna|1:Água:vírgula, "aspas":12.34:4:1:https://example.invalid/asset:fixture/asset|fixture-hash:fixture-security:fixture-concurrency:true|4|2') {
        throw 'Dados de controle divergentes após carga.'
    }
    if ((Pg 'SELECT "MigrationId" || '':'' || "ProductVersion" FROM public."__EFMigrationsHistory";') -cne $migration) {
        throw 'Histórico de migrations alterado.'
    }
    Report 'Carga, contagens das dez tabelas e histórico EF'

    Import 'import.sql' $false
    Import 'replace.sql' $true
    $inserted = Pg @'
INSERT INTO catalog."AspNetRoleClaims" ("RoleId") VALUES ('fixture-admin') RETURNING "Id";
INSERT INTO catalog."AspNetUserClaims" ("UserId") VALUES ('fixture-account') RETURNING "Id";
INSERT INTO catalog."Categorias" ("Name") VALUES ('primeiro após corte') RETURNING "Id";
INSERT INTO catalog."Bebidas" ("Name","Price","Quantity","CategoryId") VALUES ('primeiro após corte',1,1,1) RETURNING "Id";
'@
    if (($inserted -join ',') -cne '1,13,131,211') { throw 'Primeira inserção reutilizou ID ou divergiu do manifesto.' }
    Report 'Recusa de replay, repetição controlada e primeiras inserções'

    $null = Sql $admin.ConnectionString "DBCC CHECKIDENT ('dbo.AspNetUserClaims', RESEED, 2147483647) WITH NO_INFOMSGS;"
    $overflow = Join-Path $root 'overflow'
    try {
        & (Join-Path $PSScriptRoot 'Export-SqlServerCatalog.ps1') -SourceDatabase cut_origin -OutputDirectory $overflow -LocalRehearsal
        throw 'A exportação deveria recusar overflow.'
    } catch {
        if ($_.Exception.Message -notmatch 'Falha na fase c.lculo dos pr.ximos IDs' -or
            (Test-Path -LiteralPath (Join-Path $overflow 'manifest.json'))) { throw }
    } finally {
        $null = Sql $admin.ConnectionString "DBCC CHECKIDENT ('dbo.AspNetUserClaims', RESEED, 10) WITH NO_INFOMSGS;"
    }
    Report 'Recusa de overflow'
} finally {
    $env:CDB_EXPORT_SQLSERVER = $savedExport
    # The root is an absolute unique path created by this script under the system temp directory.
    $resolved = (Resolve-Path -LiteralPath $root).Path
    if ($resolved -ceq $root -and [IO.Path]::GetFileName($resolved) -match '^cdb-export-test-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
