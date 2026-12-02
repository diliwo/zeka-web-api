#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}$')][string]$FixtureId,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$SetupSource,
    [Parameter(Mandatory)][ValidateCount(1,3)][Guid[]]$OrganisationIds
)

$ErrorActionPreference = 'Stop'
$project = "zeka-beneficiary-creation-$FixtureId"
$root = Join-Path 'D:\Workspace\ZekaLocal' $project
$settingsDirectory = Join-Path $root 'settings'
$owner = [Security.Principal.WindowsIdentity]::GetCurrent()
$trusted = @($owner.User.Value,'S-1-5-18')
$engine = '0b62f5ec-15d9-4e4b-a450-817d52378eef'

function Assert-PrivateEntry([string]$Path,[bool]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force
    $acl = Get-Acl -LiteralPath $item.FullName
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
        @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
        }).Count) {
        throw 'BENEFICIARY_CREATION_PRIVATE_ENTRY_REJECTED'
    }
}

function Read-ScannedReceipt([string]$Path) {
    Assert-PrivateEntry $Path $false
    $scan = @(sonar analyze secrets $Path 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0 -or $scan -notmatch 'No secrets found') {
        throw 'BENEFICIARY_CREATION_RECEIPT_SCAN_REJECTED'
    }
    ConvertFrom-Json -AsHashtable -InputObject ([IO.File]::ReadAllText($Path))
}

function Read-DockerMetadata([string[]]$Arguments) {
    $result = @(& docker --context default @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw 'BENEFICIARY_CREATION_DOCKER_METADATA_REJECTED' }
    $result
}

if ($owner.Name -ine 'DILI_LP\herve' -or
    (Read-DockerMetadata @('info','--format','{{.ID}}')) -cne $engine -or
    [Guid]::Empty -in $OrganisationIds -or
    @($OrganisationIds | Sort-Object -Unique).Count -ne $OrganisationIds.Count) {
    throw 'BENEFICIARY_CREATION_TARGET_REJECTED'
}

Assert-PrivateEntry $root $true
if (!(Get-Acl -LiteralPath $root).AreAccessRulesProtected) { throw 'BENEFICIARY_CREATION_ROOT_ACL_REJECTED' }
Assert-PrivateEntry $settingsDirectory $true
$network = $project + '_internal'
$state = Read-ScannedReceipt (Join-Path $root 'infrastructure.json')
if ($state.project -cne $project -or $state.engineId -cne $engine -or $state.fixtureId -cne $FixtureId -or
    $state.internalNetwork -cne $network -or $state.initialisationId -cnotmatch '^[a-f0-9-]{36}$') {
    throw 'BENEFICIARY_CREATION_INFRASTRUCTURE_RECEIPT_REJECTED'
}
$networkFormat = '{{.Id}}|{{.Internal}}|{{index .Labels "com.diliwo.zeka.beneficiary-creation"}}'
if ((Read-DockerMetadata @('network','inspect',$network,'--format',$networkFormat)) -cne
    "$($state.internalNetworkId)|true|$FixtureId") {
    throw 'BENEFICIARY_CREATION_NETWORK_REJECTED'
}
$pgFormat = '{{index .Config.Labels "com.docker.compose.project"}}|{{.State.Health.Status}}|{{len .HostConfig.PortBindings}}|{{range $name,$network := .NetworkSettings.Networks}}{{$name}}{{end}}'
if ((Read-DockerMetadata @('container','inspect',"$project-postgres-1",'--format',$pgFormat)) -cne
    "$project|healthy|0|$network") {
    throw 'BENEFICIARY_CREATION_POSTGRES_REJECTED'
}
$existingClient = @(Read-DockerMetadata @('ps','-a','--filter',"label=com.docker.compose.project=$project",
    '--filter','label=com.docker.compose.service=client','--format','{{.ID}}'))
if ($existingClient.Count -or (Test-Path -LiteralPath (Join-Path $root 'synthetic-cohort.json'))) {
    throw 'BENEFICIARY_CREATION_PROFILE_ALREADY_USED'
}

$clusters = foreach ($service in 'auth','adminarea','client') {
    $serviceRoot = Join-Path $root "database\$service"
    Assert-PrivateEntry (Join-Path $root 'database') $true
    Assert-PrivateEntry $serviceRoot $true
    Assert-PrivateEntry (Join-Path $serviceRoot 'results') $true
    $receipt = Read-ScannedReceipt (Join-Path $serviceRoot 'results\result.json')
    if ($receipt.status -cne 'INITIALIZED' -or $receipt.service -cne $service -or
        $receipt.database -cne "zeka_m1_$service" -or $receipt.initializationId -cne $state.initialisationId -or
        $receipt.sourceCommit -cne $SetupSource -or $receipt.clusterId -cnotmatch '^[0-9]{1,20}$' -or
        $receipt.schemaSha256 -cnotmatch '^[a-f0-9]{64}$' -or $receipt.historySha256 -cnotmatch '^[a-f0-9]{64}$') {
        throw 'BENEFICIARY_CREATION_INSTALLATION_RECEIPT_REJECTED'
    }
    $receipt.clusterId
}
if (@($clusters | Sort-Object -Unique).Count -ne 1) { throw 'BENEFICIARY_CREATION_CLUSTER_MISMATCH' }

$inputPath = Join-Path $settingsDirectory 'client.json'
$outputPath = Join-Path $settingsDirectory 'client.beneficiary-creation.json'
Assert-PrivateEntry $inputPath $false
if (Test-Path -LiteralPath $outputPath) { throw 'BENEFICIARY_CREATION_SETTINGS_ALREADY_PRESENT' }
$key = $null
$encodedSettings = $null
try {
    # This file is owner-private input outside the development checkout.
    $settings = ConvertFrom-Json -AsHashtable -InputObject ([IO.File]::ReadAllText($inputPath))
    if ($settings.Contains('MyClientsSyntheticScope') -or $settings.Contains('BeneficiaryCreationSyntheticScope') -or
        $settings.ConnectionStrings.ClientApiConnection -cnotmatch
            '^Host=postgres;Port=5432;Database=zeka_m1_client;Username=zeka_client_runtime;') {
        throw 'BENEFICIARY_CREATION_INPUT_SETTINGS_REJECTED'
    }

    $key = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    $settings.BeneficiaryCreationSyntheticScope = @{
        Profile = 'beneficiary-creation/v1'
        InitializationId = $state.initialisationId
        InitializationSource = $SetupSource
        Organisations = @($OrganisationIds | ForEach-Object { $_.ToString('D') })
        ActiveReceiptKeyVersion = '1'
        ReceiptHmacKeys = @{ '1' = [Convert]::ToBase64String($key) }
    }
    $encodedSettings = [Text.UTF8Encoding]::new($false).GetBytes(($settings | ConvertTo-Json -Depth 40))
    $stream = [IO.File]::Open($outputPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($encodedSettings); $stream.Flush($true) }
    finally { $stream.Dispose() }
    Assert-PrivateEntry $outputPath $false
} catch {
    throw 'BENEFICIARY_CREATION_SETTINGS_NOT_WRITTEN_OR_NOT_ADMITTED'
} finally {
    if ($key) { [Array]::Clear($key) }
    if ($encodedSettings) { [Array]::Clear($encodedSettings) }
    $settings = $null
}
'BENEFICIARY_CREATION_SETTINGS_READY'
