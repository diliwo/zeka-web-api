#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}$')][string]$FixtureId,
    [Parameter(Mandatory)][ValidateSet('Infrastructure','Tls','Configure','Settings','Start')][string]$Stage,
    [ValidatePattern('^sha256:[a-f0-9]{64}$')][string]$SetupImage,
    [ValidatePattern('^[a-f0-9]{40}$')][string]$SetupSource,
    [string]$SetupRepository
)

$ErrorActionPreference = 'Stop'
$owner = [Security.Principal.WindowsIdentity]::GetCurrent()
$engine = '0b62f5ec-15d9-4e4b-a450-817d52378eef'
$project = "zeka-my-clients-$FixtureId"
$zone = "$FixtureId.my-clients.zeka-m1.test"
$root = "D:\Workspace\ZekaLocal\$project"
$deployment = Split-Path $PSScriptRoot -Parent
$templates = Join-Path $deployment 'beneficiary-lookup'
$plan = Join-Path ([IO.Path]::GetTempPath()) "$project-plan"
$encoding = [Text.UTF8Encoding]::new($false)
$mailpitImage = 'sha256:7ca367ce5f7f4b4619b8a62debc78742d66a88022e4de5fb85d2e5b220869d13'
$network = $project + '_internal'

function Invoke-LocalDocker([string[]]$Arguments) {
    $output = @(& docker --context default @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "MY_CLIENTS_DOCKER_$($Arguments[0].ToUpperInvariant()) (native $LASTEXITCODE)" }
    return $output
}
function Assert-PrivateDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    $acl = Get-Acl -LiteralPath $item.FullName
    $trusted = @($owner.User.Value, 'S-1-5-18')
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        !$acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
        @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
        }).Count) { throw 'MY_CLIENTS_PRIVATE_DIRECTORY_REJECTED' }
}
function New-PrivateDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) { throw 'MY_CLIENTS_PLAN_ALREADY_EXISTS' }
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($owner.User)
    $acl.SetAccessRuleProtection($true,$false)
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    foreach ($sid in @($owner.User,$system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
    Assert-PrivateDirectory $Path
}
function Read-ScannedFixtureSource([string]$Path) {
    $scan = @(sonar analyze secrets $Path 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0 -or $scan -notmatch 'No secrets found') { throw 'MY_CLIENTS_SOURCE_SCAN_REJECTED' }
    return [IO.File]::ReadAllText($Path)
}
function As-PowerShellLiteral([string]$Value) {
    return "'" + $Value.Replace("'","''") + "'"
}
function Resolve-FixtureTemplate([string]$TemplateName, [string]$OutputName) {
    $source = Read-ScannedFixtureSource (Join-Path $templates $TemplateName)
    # Adapt the prior fixture profile into private staging; preserve the source and old runtime.
    $source = $source.Replace('mvp02.zeka-m1.test',$zone).Replace('24446','24447').
        Replace('10.248.52.','10.248.54.').Replace('10.248.53.','10.248.55.').
        Replace('mvp02','my-clients').Replace('MVP02','MY_CLIENTS').Replace('ZEK52','ZEK53')
    if ($TemplateName -eq 'Initialize-BeneficiaryLookupDatabases.ps1') {
        $source = $source.Replace('$deployment = Split-Path $PSScriptRoot -Parent',
            ('$deployment = ' + (As-PowerShellLiteral $setupDeployment)))
    }
    if ($TemplateName -eq 'Configure-BeneficiaryLookupApplications.ps1') {
        $source = $source.Replace('(Join-Path (Split-Path $PSScriptRoot -Parent) ''ocelot.json'')',
            (As-PowerShellLiteral (Join-Path $deployment 'ocelot.json'))).
            Replace('VerificationKeyFiles=@{my-clients=', "VerificationKeyFiles=@{'my-clients'=")
    }
    if ($TemplateName -eq 'compose.infrastructure.yaml') {
        $source = $source.Replace('image: postgres:17','image: postgres@sha256:5c855ad7b85e68e48a62f34662853f38b57c1c1d80f3a927ab58034fd6d31c5e').
            Replace('image: rabbitmq:3.13.7-management','image: rabbitmq@sha256:e582c0bc7766f3342496d8485efb5a1df782b5ce3886ad017e2eaae442311f69')
    }
    if ($OutputName.EndsWith('.ps1',[StringComparison]::OrdinalIgnoreCase)) {
        $tokens = $null
        $errors = $null
        $null = [Management.Automation.Language.Parser]::ParseInput($source,[ref]$tokens,[ref]$errors)
        if ($errors.Count -gt 0) { throw "MY_CLIENTS_GENERATED_SCRIPT_INVALID ($OutputName)" }
    }
    $output = Join-Path $plan $OutputName
    if (Test-Path -LiteralPath $output) {
        if ((Read-ScannedFixtureSource $output) -cne $source) { throw 'MY_CLIENTS_STAGED_PROFILE_DRIFT' }
    } else {
        [IO.File]::WriteAllText($output,$source,$encoding)
        $null = Read-ScannedFixtureSource $output
    }
    return $output
}

function Get-MyClientsInstallationReceiptIdentity($Receipt, [string]$Service, $InitializationId) {
    if ($Receipt.status -cne 'INITIALIZED' -or $Receipt.service -cne $Service -or
        $Receipt.database -cne "zeka_m1_$Service" -or $Receipt.initializationId -cne $InitializationId -or
        $Receipt.clusterId -cnotmatch '^[0-9]{1,20}$' -or $Receipt.sourceCommit -cnotmatch '^[a-f0-9]{40}$') {
        throw 'MY_CLIENTS_SETTINGS_INSTALLATION_RECEIPT_REJECTED'
    }
    "$($Receipt.clusterId)|$($Receipt.sourceCommit)"
}

if ($MyInvocation.InvocationName -eq '.') { return }

if ($owner.Name -ine 'DILI_LP\herve' -or (docker context show) -cne 'default' -or $LASTEXITCODE -ne 0 -or
    (Invoke-LocalDocker @('info','--format','{{.ID}}')) -cne $engine) { throw 'MY_CLIENTS_WORKSTATION_REJECTED' }

if ($Stage -eq 'Infrastructure') {
    New-PrivateDirectory $plan
    $start = Resolve-FixtureTemplate 'Start-BeneficiaryLookupInfrastructure.ps1' 'Start-MyClientsInfrastructure.ps1'
    $null = Resolve-FixtureTemplate 'compose.infrastructure.yaml' 'compose.infrastructure.yaml'
    if ((Invoke-LocalDocker @('image','inspect',$mailpitImage,'--format','{{.Id}}')) -cne $mailpitImage) {
        throw 'MY_CLIENTS_MAILPIT_IMAGE_REJECTED'
    }
    & $start -FixtureId $FixtureId
    Assert-PrivateDirectory $root
    $mailpit = Invoke-LocalDocker @('run','-d','--pull','never','--name',"$project-mailpit",
        '--label',"com.diliwo.zeka.my-clients=$FixtureId",'--network',$network,'--network-alias','mailpit',
        '--read-only','--tmpfs','/tmp:rw,nosuid,nodev,size=64m','--cap-drop','ALL',
        '--security-opt','no-new-privileges=true','--log-driver','none',$mailpitImage)
    $format = '{{.Image}}|{{len .HostConfig.PortBindings}}|{{len .Mounts}}|{{len .NetworkSettings.Networks}}|{{range $name,$value := .NetworkSettings.Networks}}{{$name}}{{end}}'
    $actual = Invoke-LocalDocker @('container','inspect',$mailpit,'--format',$format)
    if ($actual -cnotmatch ('^' + [regex]::Escape($mailpitImage) + '\|0\|[01]\|1\|' + [regex]::Escape($network) + '$')) {
        throw 'MY_CLIENTS_MAILPIT_ISOLATION_REJECTED'
    }
    "MY_CLIENTS_INFRASTRUCTURE_READY $project"
    return
}

Assert-PrivateDirectory $root
Assert-PrivateDirectory $plan
if ($Stage -eq 'Tls') {
    $tls = Resolve-FixtureTemplate 'New-BeneficiaryLookupTls.ps1' 'New-MyClientsTls.ps1'
    & $tls -FixtureId $FixtureId
    return
}
if ($Stage -in @('Configure','Settings')) {
    $settings = Resolve-FixtureTemplate 'Configure-BeneficiaryLookupApplications.ps1' 'Configure-MyClientsSettings.ps1'
    if ($Stage -eq 'Configure') {
        if (!$SetupImage -or !$SetupSource) { throw 'MY_CLIENTS_SETUP_IDENTITY_REQUIRED' }
        $setupDeployment = $deployment
        if ($SetupRepository) {
            $setupDeployment = Join-Path ([IO.Path]::GetFullPath($SetupRepository)) 'Deployments\local-stack'
            if ((git --no-optional-locks -C $SetupRepository rev-parse HEAD) -cne $SetupSource -or $LASTEXITCODE -ne 0 -or
                (git --no-optional-locks -C $SetupRepository status --porcelain --untracked-files=all)) {
                throw 'MY_CLIENTS_SETUP_SOURCE_CHECKOUT_REJECTED'
            }
        }
        $setup = Resolve-FixtureTemplate 'Initialize-BeneficiaryLookupDatabases.ps1' 'Initialize-MyClientsDatabases.ps1'
        & $setup -FixtureId $FixtureId -SetupImage $SetupImage -SetupSource $SetupSource
    }

    $state = ConvertFrom-Json -AsHashtable -InputObject (Read-ScannedFixtureSource (Join-Path $root 'infrastructure.json'))
    if ($state.fixtureId -cne $FixtureId -or $state.project -cne $project -or $state.engineId -cne $engine) {
        throw 'MY_CLIENTS_SETTINGS_FIXTURE_REJECTED'
    }
    $initializations = foreach ($service in @('auth','client')) {
        $receiptPath = Join-Path $root "database\$service\results\result.json"
        $result = ConvertFrom-Json -AsHashtable -InputObject (Read-ScannedFixtureSource $receiptPath)
        Get-MyClientsInstallationReceiptIdentity $result $service $state.initialisationId
    }
    if ($initializations.Count -ne 2 -or $initializations[0] -cne $initializations[1]) {
        throw 'MY_CLIENTS_SETTINGS_INSTALLATION_IDENTITY_MISMATCH'
    }
    & $settings -FixtureId $FixtureId
    return
}

$startApps = Join-Path $PSScriptRoot 'Start-MyClientsApplications.ps1'
$null = Read-ScannedFixtureSource $startApps
& $startApps -FixtureId $FixtureId
