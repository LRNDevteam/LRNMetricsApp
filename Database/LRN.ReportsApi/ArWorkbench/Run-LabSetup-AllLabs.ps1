<#
  Runs 2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql in every lab database of one SQL Server / Azure SQL
  Managed Instance, then 3_VERIFY_ALL_LAB_DBS_ARWB.sql for all of them.

  The setup script is idempotent: it creates what is missing, adds missing columns, re-creates the
  procedures / views / functions, and inserts only master-data rows that are missing. Claim data and
  Master File Maintenance edits are kept. Run 1_RUN_IN_LRNMASTER_ARWB_Setup.sql in LRNMaster first.

  Lab databases = every ONLINE user database that has dbo.ClaimLevelData, unless -Databases is given.
  Without -Apply it only lists the databases it would run in.

  Examples
    # dry run, Entra ID (integrated / current Windows account)
    .\Run-LabSetup-AllLabs.ps1 -Server myinstance.abc123.database.windows.net -EntraIntegrated
    # apply to every lab, SQL login (prompts for the password)
    .\Run-LabSetup-AllLabs.ps1 -Server myinstance.abc123.database.windows.net -User sqladmin -Apply
    # apply to named databases only
    .\Run-LabSetup-AllLabs.ps1 -Server ... -User sqladmin -Databases PNC,InHealthDTRLRN -Apply

  Needs sqlcmd (ODBC sqlcmd 17+ or go-sqlcmd). -I is passed so QUOTED_IDENTIFIER is ON, which the
  filtered indexes and the scripts require; -b stops a database at its first error.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]   $Server,
    [string]   $User,
    [switch]   $EntraIntegrated,
    [string[]] $Databases,
    [switch]   $Apply
)
$ErrorActionPreference = 'Stop'
$here   = Split-Path -Parent $MyInvocation.MyCommand.Path
$setup  = Join-Path $here '2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql'
$verify = Join-Path $here '3_VERIFY_ALL_LAB_DBS_ARWB.sql'
$logDir = Join-Path $env:TEMP ('ARWB_LabSetup_' + (Get-Date -Format 'yyyyMMdd_HHmmss'))

$auth = @()
if ($EntraIntegrated) { $auth = @('-G') }
elseif ($User) {
    $sec = Read-Host -AsSecureString "Password for $User"
    $env:SQLCMDPASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
    $auth = @('-U', $User)
}
else { throw 'Pass -User <sql login> or -EntraIntegrated.' }

function Invoke-Sql([string]$db, [string[]]$extra) {
    & sqlcmd -S $Server -d $db @auth -I -b -C -l 60 @extra
    return $LASTEXITCODE
}

try {
    if (-not $Databases) {
        $q = "SET NOCOUNT ON; DECLARE @t TABLE (n sysname); DECLARE @n sysname, @s nvarchar(400), @h bit;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM sys.databases WHERE state_desc = 'ONLINE' AND database_id > 4;
OPEN c; FETCH NEXT FROM c INTO @n;
WHILE @@FETCH_STATUS = 0 BEGIN
  SET @h = 0; SET @s = QUOTENAME(@n) + N'.sys.sp_executesql';
  BEGIN TRY EXEC @s N'SELECT @h = CASE WHEN OBJECT_ID(N''dbo.ClaimLevelData'', N''U'') IS NULL THEN 0 ELSE 1 END', N'@h bit OUTPUT', @h = @h OUTPUT; END TRY BEGIN CATCH END CATCH;
  IF @h = 1 INSERT @t VALUES (@n);
  FETCH NEXT FROM c INTO @n;
END
SELECT n FROM @t ORDER BY n;"
        $Databases = & sqlcmd -S $Server -d master @auth -I -b -C -h -1 -W -Q $q | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() }
        if ($LASTEXITCODE -ne 0) { throw 'Could not list the lab databases.' }
    }
    Write-Output "Lab databases on ${Server}: $($Databases.Count)"
    $Databases | ForEach-Object { Write-Output "  $_" }
    if (-not $Apply) { Write-Output "`nDry run. Add -Apply to run the setup script in these databases."; return }

    New-Item -ItemType Directory -Force $logDir | Out-Null
    $results = foreach ($db in $Databases) {
        $log = Join-Path $logDir "$db.log"
        Write-Output "Running setup in $db ..."
        $rc = Invoke-Sql $db @('-i', $setup, '-o', $log)
        [pscustomobject]@{ Database = $db; Result = $(if ($rc -eq 0) { 'OK' } else { "FAILED (see $log)" }) }
    }
    $results | Format-Table -AutoSize | Out-String -Width 200

    Write-Output 'Verifying ...'
    $vlog = Join-Path $logDir '_verify.log'
    Invoke-Sql 'master' @('-i', $verify, '-o', $vlog, '-W', '-s', '|') | Out-Null
    Get-Content $vlog
    Write-Output "`nLogs: $logDir"
}
finally {
    Remove-Item Env:\SQLCMDPASSWORD -ErrorAction SilentlyContinue
}
