<#
.SYNOPSIS
    The steps of backdafuckup's setup (installer/backdafuckup.iss) that are simpler in PowerShell than in the setup's
    Pascal script. Windows PowerShell 5.1; every step appends what it does to -Log, which the setup copies into its own
    log. A failed step ends with a line "ERROR: ..." and exit code 1, unless the step names other exit codes.

    -Step Busy       What an update would interrupt, asked of the running service on /health/busy (this machine only).
                     The list goes to -Out. Exit 0: nothing runs (or the service is stopped); 3: sessions run;
                     4: only instant recoveries run (a restart pauses their disks); 5: the server cannot tell
                     (it does not answer, or its version has no /health/busy).
    -Step Stop       Stops the service and waits for its process to end (60 s, then the process is ended).
    -Step Save       Copies the program folder to "<folder>.previous", to go back to after a failed update.
    -Step Configure  Fresh install: the catalog database (installs PostgreSQL 17, with the Visual C++ runtime it needs when
                     the server lacks it, or uses the PostgreSQL on this server),
                     appsettings.json, the rights on %ProgramData%\backdafuckup, the service and the firewall rules.
                     An existing appsettings.json is kept, and with it the catalog it names.
    -Step Start      Starts the service and waits up to 3 minutes for https://localhost:<port>/health. Exit 6 if it
                     does not answer. Writes "port=<port>" to -Out.
    -Step Restore    Puts "<folder>.previous" back and starts it.
    -Step Uninstall  Stops and deletes the service and removes its firewall rules. Data, PostgreSQL and repositories stay.
#>
param(
    [Parameter(Mandatory)][ValidateSet('Busy', 'Stop', 'Save', 'Configure', 'Start', 'Restore', 'Uninstall')][string]$Step,
    [string]$AppDir = "$env:ProgramFiles\backdafuckup",
    [int]$Port = 0,
    # Configure: 'install' (PostgreSQL 17 from the EDB binaries) or 'existing' (the PostgreSQL service on this server).
    [string]$Postgres = 'install',
    # Configure: the EDB ZIP downloaded beforehand, for a server without internet access.
    [string]$PostgresZip = '',
    # Configure: Microsoft's installer of the Visual C++ 2015-2022 runtime (x64), run when PostgreSQL does not start.
    [string]$VcRedist = '',
    # Configure with 'existing': a file with the password of the superuser postgres (read once, not kept).
    [string]$PostgresPasswordFile = '',
    [switch]$Firewall,
    # Configure: addresses that may reach the NFS server of instant recovery, comma-separated; '*' for any; empty for no rules.
    [string]$NfsClients = '',
    [string]$Log = (Join-Path $env:TEMP 'backdafuckup-setup.log'),
    [string]$Out = ''
)

$ErrorActionPreference = 'Stop'
# PostgreSQL's tools answer in English, like this script: their messages end up in the setup's error texts, and a
# translated message would come through the console's code page garbled.
$env:LC_MESSAGES = 'C'
$ProgressPreference = 'SilentlyContinue'

$ServiceName = 'backdafuckup'
$DataDir = Join-Path $env:ProgramData 'backdafuckup'
$Exe = Join-Path $AppDir 'backdafuckup.exe'

# PostgreSQL 17 from the EDB binaries ZIP: pinned, so that the setup installs exactly what was tested.
$PgVersion = '17.11'
$PgZipName = "postgresql-$PgVersion-1-windows-x64-binaries.zip"
$PgUrl = "https://get.enterprisedb.com/postgresql/$PgZipName"
$PgSha256 = '6eabdf00d2893713b75db4336a23c3fdf505f056e217ec6e2e95d901750cfea3'
$PgHome = Join-Path $env:ProgramFiles 'PostgreSQL\17'
$PgData = Join-Path $env:ProgramData 'PostgreSQL\17\data'
$PgService = 'postgresql-17'

function Write-Log([string]$Text) {
    $line = "$(Get-Date -Format 'HH:mm:ss') [$Step] $Text"
    Add-Content -Path $Log -Value $line -Encoding UTF8
    Write-Host $line
}

function Write-Out([string[]]$Lines) {
    if ($Out) { Set-Content -Path $Out -Value $Lines -Encoding UTF8 }
}

function Get-HttpsPort {
    if ($Port -gt 0) { return $Port }
    $config = Join-Path $DataDir 'appsettings.json'
    if (Test-Path $config) {
        try {
            $json = Get-Content $config -Raw | ConvertFrom-Json
            if ($json.Server -and $json.Server.HttpsPort) { return [int]$json.Server.HttpsPort }
        }
        catch { Write-Log "$config cannot be read as JSON ($($_.Exception.Message)); assuming port 9555." }
    }
    return 9555
}

# A request to the local server. Its certificate is its own (self-signed unless replaced): any is accepted, as only
# localhost is asked. Returns @{ Status; Body }; Status 0 when the server does not answer.
function Invoke-Local([string]$Path, [int]$TimeoutSeconds = 15) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    [Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
    $url = "https://localhost:$(Get-HttpsPort)$Path"
    $request = [Net.HttpWebRequest]::Create($url)
    $request.Timeout = $TimeoutSeconds * 1000
    try {
        $response = $request.GetResponse()
        try {
            $reader = New-Object IO.StreamReader($response.GetResponseStream(), [Text.Encoding]::UTF8)
            return @{ Status = [int]$response.StatusCode; Body = $reader.ReadToEnd(); Url = $url }
        }
        finally { $response.Close() }
    }
    catch [Net.WebException] {
        if ($_.Exception.Response) { return @{ Status = [int]$_.Exception.Response.StatusCode; Body = ''; Url = $url } }
        return @{ Status = 0; Body = $_.Exception.Message; Url = $url }
    }
}

function New-Password {
    # Letters and digits only: the password goes into a connection string and into SQL.
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

# A Windows status (0xC0000135: a DLL not found) reads better in hex than as a negative number.
function Format-ExitCode([int]$Code) {
    if ($Code -lt 0) { return '0x{0:X8}' -f $Code }
    return "$Code"
}

function Invoke-Native([string]$File, [string[]]$Arguments, [string]$What) {
    $output = (& $File @Arguments 2>&1 | Out-String).Trim()
    if ($output) { Write-Log $output }
    if ($LASTEXITCODE -ne 0) {
        $message = "$What failed (exit code $(Format-ExitCode $LASTEXITCODE))"
        if ($output) { $message += ": $output" }
        throw $message
    }
}

function Step-Busy {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service -or $service.Status -ne 'Running') {
        Write-Log 'The service does not run: an update interrupts nothing.'
        Write-Out @()
        return 0
    }

    $answer = Invoke-Local '/health/busy'
    if ($answer.Status -ne 200) {
        $why = if ($answer.Status -eq 0) { "it does not answer ($($answer.Body))" } elseif ($answer.Status -eq 404) { 'its version cannot tell (no /health/busy)' } else { "it answered $($answer.Status)" }
        Write-Log "Asking the server what runs at $($answer.Url) failed: $why."
        Write-Out @("The running server cannot say whether sessions run: $why. Look at Running now on Home before you continue.")
        return 5
    }

    $sessions = @(); $instant = @(); $count = 0
    foreach ($line in ($answer.Body -split "`n")) {
        if ($line -match '^sessions: (\d+)') { $count = [int]$Matches[1] }
        elseif ($line -match '^session: (.+)$') { $sessions += $Matches[1].Trim() }
        elseif ($line -match '^instant-recovery: (.+)$') { $instant += $Matches[1].Trim() }
    }

    $lines = @()
    if ($sessions.Count -gt 0) { $lines += 'Sessions:'; $lines += ($sessions | ForEach-Object { "  $_" }) }
    if ($instant.Count -gt 0) { $lines += 'Instant recoveries (their VMs pause while the service restarts):'; $lines += ($instant | ForEach-Object { "  $_" }) }
    Write-Out $lines
    Write-Log "$count session(s), $($instant.Count) VM(s) in instant recovery."
    if ($count -gt 0) { return 3 }
    if ($instant.Count -gt 0) { return 4 }
    return 0
}

function Step-Stop {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service) { Write-Log 'No service to stop.'; return 0 }
    $processId = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    if ($service.Status -ne 'Stopped') {
        Write-Log 'Stopping the service.'
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try { $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) } catch { Write-Log 'The service did not stop within 60 seconds.' }
    }
    # "Stopped" comes before the process has released its files.
    if ($processId -gt 0) {
        Wait-Process -Id $processId -Timeout 60 -ErrorAction SilentlyContinue
        if (Get-Process -Id $processId -ErrorAction SilentlyContinue) {
            Write-Log "Process $processId still runs after 60 seconds; ending it."
            Stop-Process -Id $processId -Force
            Start-Sleep -Seconds 2
        }
    }
    Write-Log 'Stopped.'
    return 0
}

function Invoke-Robocopy([string]$From, [string]$To) {
    & robocopy.exe $From $To /MIR /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    # 0-7: copied (or nothing to copy); 8 and above: failures.
    if ($LASTEXITCODE -ge 8) { throw "Copying $From to $To failed (robocopy $LASTEXITCODE)." }
}

function Step-Save {
    if (-not (Test-Path $Exe)) { Write-Log "$Exe does not exist: nothing to keep."; return 0 }
    Write-Log "Keeping the installed version in $AppDir.previous."
    Invoke-Robocopy $AppDir "$AppDir.previous"
    return 0
}

function Set-DataFolderRights {
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    # The folder holds the catalog's password, the key ring and the server's certificate: SYSTEM and administrators only.
    # The rights are set on the folder, and what is in it inherits them: "/inheritance:r /grant:r ...(OI)(CI)... /T"
    # would leave files that exist already without any entry (the folder flags do not apply to files).
    Invoke-Native 'icacls.exe' @($DataDir, '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '/Q') 'Setting the rights on the data folder'
    if (Get-ChildItem $DataDir -Force | Select-Object -First 1) {
        Invoke-Native 'icacls.exe' @("$DataDir\*", '/reset', '/T', '/Q') 'Letting the data folder''s content inherit its rights'
    }
}

function Get-PostgresZip {
    if ($PostgresZip) {
        if (-not (Test-Path $PostgresZip)) { throw "$PostgresZip does not exist." }
        $zip = $PostgresZip
    }
    else {
        $zip = Join-Path $env:TEMP $PgZipName
        if (-not (Test-Path $zip) -or (Get-FileHash $zip -Algorithm SHA256).Hash -ne $PgSha256) {
            Write-Log "Downloading $PgUrl."
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            try { Invoke-WebRequest -Uri $PgUrl -OutFile $zip -UseBasicParsing }
            catch { throw "Downloading $PgUrl failed: $($_.Exception.Message.TrimEnd('.')). Download it on another machine and run the setup with /PGZIP=<file>." }
        }
    }
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    if ($hash -ne $PgSha256) { throw "$zip is not $PgZipName (SHA-256 $hash, expected $PgSha256)." }
    return $zip
}

# The program folder gets the rights of Program Files (users may read and run). Unpacked in the administrator's temp
# folder and moved, it would keep that folder's rights, and the service account could not start pg_ctl.exe.
function Reset-PostgresProgramRights {
    Invoke-Native 'icacls.exe' @($PgHome, '/reset', '/T', '/Q') 'Resetting the rights on the PostgreSQL program folder'
}

# The EDB binaries need the Visual C++ 2015-2022 runtime (x64), which a plain Windows Server lacks: there, every
# PostgreSQL program ends at once with 0xC0000135 (a DLL not found). The setup carries Microsoft's installer for it and
# runs it only then.
function Confirm-PostgresRuns {
    $postgres = Join-Path $PgHome 'bin\postgres.exe'
    & $postgres --version 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) { return }
    $code = Format-ExitCode $LASTEXITCODE
    $download = 'https://aka.ms/vs/17/release/vc_redist.x64.exe'
    if (-not $VcRedist -or -not (Test-Path $VcRedist)) {
        throw "PostgreSQL does not start on this server (exit code $code): it needs the Microsoft Visual C++ 2015-2022 runtime (x64). Install it from $download and run the setup again."
    }
    Write-Log "PostgreSQL does not start (exit code $code): installing the Microsoft Visual C++ 2015-2022 runtime (x64) it needs."
    $redistLog = Join-Path $env:TEMP 'backdafuckup-vc-redist.log'
    $process = Start-Process -FilePath $VcRedist -ArgumentList '/install', '/quiet', '/norestart', '/log', "`"$redistLog`"" -Wait -PassThru
    # 1638: the same or a newer version is installed already; 3010: installed, a restart completes it.
    if ($process.ExitCode -notin 0, 1638, 3010) {
        throw "Installing the Microsoft Visual C++ runtime failed (exit code $($process.ExitCode)); its log is $redistLog."
    }
    Write-Log "Visual C++ runtime installed (exit code $($process.ExitCode))."
    & $postgres --version 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "PostgreSQL does not start on this server even with the Visual C++ runtime installed (exit code $(Format-ExitCode $LASTEXITCODE)). Restart the server and run the setup again; the log of the runtime's installation is $redistLog."
    }
}

function Install-Postgres([string]$SuperuserFile) {
    if (Get-Service -Name $PgService -ErrorAction SilentlyContinue) {
        # A setup that stopped half way installed it already.
        if (-not (Test-Path $SuperuserFile)) { throw "The service $PgService exists, but $SuperuserFile does not. Run the setup again and choose the PostgreSQL on this server." }
        Write-Log "$PgService exists already; using it."
        Reset-PostgresProgramRights
        Start-Service -Name $PgService
        return (Get-Content $SuperuserFile -Raw).Trim()
    }

    if (-not (Test-Path (Join-Path $PgHome 'bin\postgres.exe'))) {
        $zip = Get-PostgresZip
        $extract = Join-Path $env:TEMP 'backdafuckup-pgsql'
        if (Test-Path $extract) { Remove-Item -Recurse -Force $extract }
        New-Item -ItemType Directory -Force -Path $extract | Out-Null
        Write-Log "Unpacking $zip."
        Invoke-Native 'tar.exe' @('-xf', $zip, '-C', $extract) 'Unpacking PostgreSQL'
        New-Item -ItemType Directory -Force -Path (Split-Path $PgHome) | Out-Null
        Move-Item (Join-Path $extract 'pgsql') $PgHome
        Remove-Item -Recurse -Force $extract
    }
    Reset-PostgresProgramRights
    Confirm-PostgresRuns

    if (Test-Path (Join-Path $PgData 'PG_VERSION')) { throw "$PgData holds a database cluster already, but no service $PgService runs it." }
    New-Item -ItemType Directory -Force -Path $PgData | Out-Null
    Invoke-Native 'icacls.exe' @($PgData, '/grant', 'NT AUTHORITY\NetworkService:(OI)(CI)F', '/T', '/Q') 'Setting the rights on the PostgreSQL data folder'

    $superuser = New-Password
    $pwFile = Join-Path $env:TEMP 'backdafuckup-pg-init.txt'
    Set-Content -Path $pwFile -Value $superuser -NoNewline -Encoding ascii
    try {
        Write-Log "Creating the database cluster in $PgData."
        Invoke-Native (Join-Path $PgHome 'bin\initdb.exe') @('-D', $PgData, '-U', 'postgres', "--pwfile=$pwFile", '-E', 'UTF8', '--locale=C', '--auth=scram-sha-256') 'initdb'
    }
    finally { Remove-Item -Force $pwFile }

    # Before the service starts: the superuser's password is not lost if anything after this fails.
    Set-Content -Path $SuperuserFile -Value $superuser -NoNewline -Encoding ascii
    Invoke-Native 'icacls.exe' @($PgData, '/grant', 'NT AUTHORITY\NetworkService:(OI)(CI)F', '/T', '/Q') 'Setting the rights on the PostgreSQL data folder'
    # Local connections only (the default listen_addresses of initdb is localhost).
    Invoke-Native (Join-Path $PgHome 'bin\pg_ctl.exe') @('register', '-N', $PgService, '-D', $PgData, '-U', 'NT AUTHORITY\NetworkService', '-S', 'auto') 'Registering the PostgreSQL service'
    Start-Service -Name $PgService
    Write-Log "PostgreSQL $PgVersion runs as the service $PgService; the password of its superuser postgres is in $SuperuserFile."
    return $superuser
}

function Find-Psql {
    if (Test-Path (Join-Path $PgHome 'bin\psql.exe')) { return (Join-Path $PgHome 'bin\psql.exe') }
    foreach ($service in @(Get-CimInstance Win32_Service -Filter "Name LIKE 'postgresql%'")) {
        if ($service.PathName -match '^"?([^"]+\\bin)\\pg_ctl\.exe') {
            $psql = Join-Path $Matches[1] 'psql.exe'
            if (Test-Path $psql) { return $psql }
        }
    }
    throw 'psql.exe of the PostgreSQL on this server cannot be found.'
}

function Invoke-Psql([string]$Psql, [string]$Superuser, [string]$Sql, [string]$Database = 'postgres') {
    $env:PGPASSWORD = $Superuser
    try {
        $output = & $Psql -h localhost -U postgres -d $Database -v ON_ERROR_STOP=1 -tA -c $Sql 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw "psql failed (exit code $LASTEXITCODE): $($output.Trim())" }
        return $output.Trim()
    }
    finally { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue }
}

function Step-Configure {
    Set-DataFolderRights
    $config = Join-Path $DataDir 'appsettings.json'
    $httpsPort = Get-HttpsPort
    $pgServiceName = ''
    if (Test-Path $config) {
        Write-Log "$config exists: kept, with the catalog it names."
    }
    else {
        $superuserFile = Join-Path $DataDir 'postgres-superuser.txt'
        if ($Postgres -eq 'existing') {
            if (-not $PostgresPasswordFile -or -not (Test-Path $PostgresPasswordFile)) { throw 'The password of the PostgreSQL superuser postgres is missing (/PGPASSWORDFILE=<file>).' }
            $superuser = (Get-Content $PostgresPasswordFile -Raw).Trim()
        }
        else {
            $superuser = Install-Postgres $superuserFile
        }

        $psql = Find-Psql
        # The service may need a moment to accept connections.
        for ($attempt = 1; ; $attempt++) {
            try { Invoke-Psql $psql $superuser 'select 1' | Out-Null; break }
            catch { if ($attempt -ge 15) { throw "PostgreSQL on localhost does not accept the superuser postgres: $($_.Exception.Message)" }; Start-Sleep -Seconds 2 }
        }

        $password = New-Password
        if ((Invoke-Psql $psql $superuser "select count(*) from pg_roles where rolname = 'backdafuckup'") -eq '0') {
            Invoke-Psql $psql $superuser "CREATE ROLE backdafuckup LOGIN PASSWORD '$password'" | Out-Null
            Write-Log 'Role backdafuckup created.'
        }
        else {
            Invoke-Psql $psql $superuser "ALTER ROLE backdafuckup LOGIN PASSWORD '$password'" | Out-Null
            Write-Log 'Role backdafuckup exists; it has a new password.'
        }
        if ((Invoke-Psql $psql $superuser "select count(*) from pg_database where datname = 'backdafuckup'") -eq '0') {
            Invoke-Psql $psql $superuser 'CREATE DATABASE backdafuckup OWNER backdafuckup' | Out-Null
            Write-Log 'Database backdafuckup created.'
        }
        else {
            Write-Log 'Database backdafuckup exists; the server uses it as its catalog.'
        }

        $settings = [ordered]@{
            ConnectionStrings = [ordered]@{ Catalog = "Host=localhost;Port=5432;Database=backdafuckup;Username=backdafuckup;Password=$password" }
            Server = [ordered]@{ HttpsPort = $httpsPort }
        }
        [IO.File]::WriteAllText($config, ($settings | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        Write-Log "$config written (catalog on localhost, port $httpsPort)."
    }

    $pg = @(Get-CimInstance Win32_Service -Filter "Name LIKE 'postgresql%'")
    if ($pg.Count -eq 1) { $pgServiceName = $pg[0].Name }

    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        # The path in quotes: it has spaces (New-Service keeps it as given; sc.exe called from here would not).
        $service = @{
            Name = $ServiceName
            BinaryPathName = "`"$Exe`""
            DisplayName = 'backdafuckup backup server'
            Description = 'Open-source backup of VMs (XCP-ng, XenServer, vSphere), Kubernetes namespaces and physical computers'
            StartupType = 'Automatic'
        }
        if ($pgServiceName) { $service.DependsOn = $pgServiceName }
        New-Service @service | Out-Null
        Invoke-Native 'sc.exe' @('config', $ServiceName, 'start=', 'delayed-auto') 'Setting the service to a delayed start'
        # Restarts after a failure: 10 s, 1 min, 5 min; the count starts again after a day.
        Invoke-Native 'sc.exe' @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/10000/restart/60000/restart/300000') 'Setting the service''s restarts'
        Write-Log "Service $ServiceName created$(if ($pgServiceName) { ", started after $pgServiceName" })."
    }

    if ($Firewall) {
        # Browsers, scripts, guest agents, proxies, tape agents and mover pods reach the server on this port.
        Get-NetFirewallRule -DisplayName 'backdafuckup HTTPS*', 'backdafuckup 9555' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName "backdafuckup HTTPS (TCP $httpsPort)" -Direction Inbound -Protocol TCP -LocalPort $httpsPort -Program $Exe -Action Allow | Out-Null
        Write-Log "Firewall rule 'backdafuckup HTTPS (TCP $httpsPort)' added."
    }

    if ($NfsClients.Trim()) {
        $remote = if ($NfsClients.Trim() -eq '*') { @('Any') } else { @($NfsClients -split '[,; ]+' | Where-Object { $_ }) }
        $rules = @(
            @{ Name = 'backdafuckup NFS portmapper (TCP)'; Protocol = 'TCP'; Port = 111 },
            @{ Name = 'backdafuckup NFS portmapper (UDP)'; Protocol = 'UDP'; Port = 111 },
            @{ Name = 'backdafuckup NFS (TCP)'; Protocol = 'TCP'; Port = 2049 },
            @{ Name = 'backdafuckup NFS mount (TCP)'; Protocol = 'TCP'; Port = 20048 },
            @{ Name = 'backdafuckup NFS mount (UDP)'; Protocol = 'UDP'; Port = 20048 }
        )
        foreach ($rule in $rules) {
            Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            New-NetFirewallRule -DisplayName $rule.Name -Direction Inbound -Protocol $rule.Protocol -LocalPort $rule.Port -RemoteAddress $remote -Program $Exe -Action Allow | Out-Null
        }
        Write-Log "Firewall rules for instant recovery's NFS server added (from: $($remote -join ', '))."
    }
    Write-Out @("port=$httpsPort")
    return 0
}

function Step-Start {
    $httpsPort = Get-HttpsPort
    Write-Out @("port=$httpsPort")
    Write-Log 'Starting the service.'
    try { Start-Service -Name $ServiceName }
    catch { Write-Log "Starting the service failed: $($_.Exception.Message)" }
    # At its start the server updates the catalog database; it waits up to three minutes for it.
    $deadline = (Get-Date).AddMinutes(3)
    while ((Get-Date) -lt $deadline) {
        $answer = Invoke-Local '/health' 5
        if ($answer.Status -eq 200) { Write-Log "$($answer.Url) answers."; return 0 }
        Start-Sleep -Seconds 3
    }
    Write-Log "https://localhost:$httpsPort/health did not answer within 3 minutes. The server's log is in $DataDir\logs."
    return 6
}

function Step-Restore {
    if (-not (Test-Path (Join-Path "$AppDir.previous" 'backdafuckup.exe'))) { throw "$AppDir.previous holds no earlier version." }
    Step-Stop | Out-Null
    Write-Log "Putting $AppDir.previous back."
    Invoke-Robocopy "$AppDir.previous" $AppDir
    # Windows' list of apps shows the version that runs again, not the one that failed.
    $version = ((Get-Item $Exe).VersionInfo.ProductVersion -split '\+')[0]
    Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | Where-Object { (Get-ItemProperty $_.PSPath).DisplayName -eq 'backdafuckup' } | ForEach-Object {
        Set-ItemProperty -Path $_.PSPath -Name DisplayVersion -Value $version
    }
    Write-Log "Version $version is back."
    return (Step-Start)
}

function Step-Uninstall {
    Step-Stop | Out-Null
    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        Invoke-Native 'sc.exe' @('delete', $ServiceName) 'Deleting the service'
        Write-Log 'Service deleted.'
    }
    Get-NetFirewallRule -DisplayName 'backdafuckup HTTPS*', 'backdafuckup 9555', 'backdafuckup NFS*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Write-Log 'Firewall rules removed.'
    return 0
}

try {
    $code = switch ($Step) {
        'Busy' { Step-Busy }
        'Stop' { Step-Stop }
        'Save' { Step-Save }
        'Configure' { Step-Configure }
        'Start' { Step-Start }
        'Restore' { Step-Restore }
        'Uninstall' { Step-Uninstall }
    }
    exit ([int]($code | Select-Object -Last 1))
}
catch {
    Write-Log "ERROR: $($_.Exception.Message)"
    if ($Out) { Add-Content -Path $Out -Value "ERROR: $($_.Exception.Message)" -Encoding UTF8 }
    exit 1
}
