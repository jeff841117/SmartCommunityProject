# 建立整合測試專用資料庫 sql_db_phase1_tests。
#
# 做法：把來源資料庫（預設 sql_db_test）做一份 COPY_ONLY 備份，再還原成新的測試資料庫。
# - COPY_ONLY 備份是唯讀操作，不會影響來源資料庫，也不會打斷它原本的備份鏈。
# - 還原後 schema、約束、預設值都和來源一致；資料也會一起複製，
#   但測試每次執行前會自己清空預約、排隊資料，並建立測試設備。
# - 資料庫檔案放在專案根目錄的 .testdb（已列入 .gitignore）。
#
# 用法（在專案根目錄執行）：
#   powershell -ExecutionPolicy Bypass -File tests\setup-test-database.ps1
param(
    [string]$SourceDatabase = "sql_db_test",
    [string]$TestDatabase = "sql_db_phase1_tests",
    [string]$Server = "(localdb)\MSSQLLocalDB"
)

$ErrorActionPreference = "Stop"

if (-not $TestDatabase.EndsWith("_tests")) {
    throw "測試資料庫名稱必須以 _tests 結尾，避免覆蓋到真實資料庫。"
}

$dataDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) ".testdb"
New-Item -ItemType Directory -Force $dataDirectory | Out-Null
$backupFile = Join-Path $dataDirectory "$SourceDatabase.schema-source.bak"

function Invoke-Sql([string]$sql) {
    $connection = New-Object System.Data.SqlClient.SqlConnection "Data Source=$Server;Initial Catalog=master;Integrated Security=True"
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 600
        $command.CommandText = $sql
        $table = New-Object System.Data.DataTable
        $table.Load($command.ExecuteReader())
        return ,$table
    }
    finally {
        $connection.Close()
    }
}

Write-Host "1/3 備份來源資料庫 $SourceDatabase（COPY_ONLY）..."
Invoke-Sql "BACKUP DATABASE [$SourceDatabase] TO DISK = N'$backupFile' WITH COPY_ONLY, INIT" | Out-Null

Write-Host "2/3 還原成 $TestDatabase ..."
$files = Invoke-Sql "RESTORE FILELISTONLY FROM DISK = N'$backupFile'"
$moves = ($files.Rows | ForEach-Object {
    $extension = if ($_.Type -eq 'L') { 'ldf' } else { 'mdf' }
    "MOVE N'$($_.LogicalName)' TO N'$dataDirectory\$($TestDatabase)_$($_.LogicalName).$extension'"
}) -join ", "

Invoke-Sql @"
IF DB_ID('$TestDatabase') IS NOT NULL
BEGIN
    ALTER DATABASE [$TestDatabase] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [$TestDatabase];
END;
RESTORE DATABASE [$TestDatabase] FROM DISK = N'$backupFile' WITH $moves, REPLACE;
"@ | Out-Null

Remove-Item $backupFile
Write-Host "3/3 完成。執行測試：dotnet test tests/sql.Tests"
