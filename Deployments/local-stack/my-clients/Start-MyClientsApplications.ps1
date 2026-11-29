#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}$')][string]$FixtureId,
    [switch]$Enrollment,
    [switch]$UseAttestedOwnerConfiguration,
    [ValidatePattern('^sha256:[a-f0-9]{64}$')][string]$ExpectedClientImage,
    [ValidatePattern('^sha256:[a-f0-9]{64}$')][string]$PreviousClientImage
)

$ErrorActionPreference = 'Stop'
$project = "zeka-my-clients-$FixtureId"
$zone = "$FixtureId.my-clients.zeka-m1.test"
$root = "D:\Workspace\ZekaLocal\$project"
$internal = $project + '_internal'
$edge = $project + '_edge'
$engine = '0b62f5ec-15d9-4e4b-a450-817d52378eef'
$owner = [Security.Principal.WindowsIdentity]::GetCurrent()
function Invoke-LocalDocker([string[]]$Arguments) {
    $output = @(& docker --context default @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "MY_CLIENTS_DOCKER_$($Arguments[0].ToUpperInvariant()) (native $LASTEXITCODE)" }
    return $output
}

function Assert-ProtectedSettingsEntry([string]$Path,[bool]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'MY_CLIENTS_SETTINGS_PATH_REJECTED'
    }
    $acl = Get-Acl -LiteralPath $Path
    $trusted = @($owner.User.Value,'S-1-5-18')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
        @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
        }).Count -gt 0) { throw 'MY_CLIENTS_SETTINGS_ACL_REJECTED' }
}
function Get-FixtureSettingsMount([string]$Path) {
    return 'bind|/mnt/d/' + $Path.Substring(3).Replace('\','/') + '|false'
}
function Get-ObservedClientMount([string]$Container) {
    return Invoke-LocalDocker @('container','inspect',$Container,'--format',
        '{{range .Mounts}}{{if eq .Destination "/app/appsettings.LocalStack.json"}}{{.Type}}|{{.Source}}|{{.RW}}{{end}}{{end}}')
}

function Wait-FixtureHttps([string]$Url, [string]$HostHeader) {
    $curlArguments = @('exec',"$project-frontend-1",'curl','--noproxy','*','--cacert','/run/secrets/fixture-ca.pem',
        '--max-time','3','--fail','--silent','--output','/dev/null')
    if ($HostHeader) { $curlArguments += @('--header',"Host: $HostHeader") }
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        $discard = @(& docker --context default @curlArguments $Url 2>&1)
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 1
    }
    throw "MY_CLIENTS_PRIVATE_HTTPS_NOT_READY ($Url)"
}

if ($MyInvocation.InvocationName -eq '.') { return }

$transition = [bool]$PreviousClientImage
if (($Enrollment -and ($UseAttestedOwnerConfiguration -or $ExpectedClientImage -or $transition)) -or
    (($UseAttestedOwnerConfiguration -or $transition) -and !$ExpectedClientImage) -or
    ($transition -and $PreviousClientImage -ceq $ExpectedClientImage)) {
    throw 'MY_CLIENTS_CLIENT_TRANSITION_PARAMETERS_REJECTED'
}

$rootAcl = Get-Acl -LiteralPath $root
if ($owner.Name -ine 'DILI_LP\herve' -or !$rootAcl.AreAccessRulesProtected -or
    $rootAcl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
    ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (docker context show) -cne 'default' -or $LASTEXITCODE -ne 0 -or
    (Invoke-LocalDocker @('info','--format','{{.ID}}')) -cne $engine) {
    throw 'MY_CLIENTS_WORKSTATION_REJECTED'
}

Assert-ProtectedSettingsEntry $root $true
$settingsDirectory = Join-Path $root 'settings'
Assert-ProtectedSettingsEntry $settingsDirectory $true
$originalConfig = Join-Path $settingsDirectory 'client.json'
$qualifiedConfig = Join-Path $settingsDirectory 'client.non-worker-owner.json'
Assert-ProtectedSettingsEntry $originalConfig $false

$statePath = Join-Path $root 'infrastructure.json'
$composeFile = Join-Path $PSScriptRoot 'compose.applications.yaml'
foreach ($path in @($statePath,$composeFile)) {
    $scan = @(sonar analyze secrets $path 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0 -or $scan -notmatch 'No secrets found') { throw 'MY_CLIENTS_SOURCE_SCAN_REJECTED' }
}
$state = ConvertFrom-Json -AsHashtable -InputObject ([IO.File]::ReadAllText($statePath))
if ($state.project -cne $project -or $state.engineId -cne $engine -or $state.fixtureId -cne $FixtureId -or
    $state.internalNetwork -cne $internal -or $state.edgeNetwork -cne $edge) {
    throw 'MY_CLIENTS_NETWORK_RECEIPT_REJECTED'
}
$networkFormat = '{{.Id}}|{{index .Labels "com.diliwo.zeka.my-clients"}}|{{.Internal}}'
if ((Invoke-LocalDocker @('network','inspect',$internal,'--format',$networkFormat)) -cne "$($state.internalNetworkId)|$FixtureId|true" -or
    (Invoke-LocalDocker @('network','inspect',$edge,'--format',$networkFormat)) -cne "$($state.edgeNetworkId)|$FixtureId|false") {
    throw 'MY_CLIENTS_NETWORK_REJECTED'
}
$pgRabbitFormat = '{{index .Config.Labels "com.docker.compose.project"}}|{{.State.Status}}|{{.State.Health.Status}}|{{len .HostConfig.PortBindings}}'
foreach ($dependency in @('postgres','rabbitmq')) {
    if ((Invoke-LocalDocker @('container','inspect',"$project-$dependency-1",'--format',$pgRabbitFormat)) -cne "$project|running|healthy|0") {
        throw 'MY_CLIENTS_INFRASTRUCTURE_NOT_READY'
    }
}
$mailpitFormat = '{{index .Config.Labels "com.diliwo.zeka.my-clients"}}|{{.State.Status}}|{{len .HostConfig.PortBindings}}|{{len .NetworkSettings.Networks}}|{{range $name,$value := .NetworkSettings.Networks}}{{$name}}{{end}}'
if ((Invoke-LocalDocker @('container','inspect',"$project-mailpit",'--format',$mailpitFormat)) -cne "$FixtureId|running|0|1|$internal") {
    throw 'MY_CLIENTS_MAILPIT_NOT_READY'
}

$env:ZEKA_MY_CLIENTS_RUNTIME_ROOT = $root
$env:ZEKA_MY_CLIENTS_INTERNAL_NETWORK = $internal
$env:ZEKA_MY_CLIENTS_EDGE_NETWORK = $edge
$env:ZEKA_MY_CLIENTS_DNS_ZONE = $zone
$clientSettings = $originalConfig
if ($UseAttestedOwnerConfiguration -or $transition) {
    $receiptPath = Join-Path $settingsDirectory 'client.non-worker-owner.receipt.json'
    Assert-ProtectedSettingsEntry $qualifiedConfig $false
    Assert-ProtectedSettingsEntry $receiptPath $false
    $scan = @(sonar analyze secrets $receiptPath 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0 -or $scan -notmatch 'No secrets found') { throw 'MY_CLIENTS_OWNER_RECEIPT_SCAN_REJECTED' }
    $receipt = ConvertFrom-Json -AsHashtable -InputObject ([IO.File]::ReadAllText($receiptPath))
    if ($receipt.project -cne $project -or $receipt.initializationId -cne $state.initialisationId -or
        !$receipt.activeOwner -or !$receipt.noStaffProjection -or !$receipt.fingerprintsMatch -or
        (Get-FileHash -LiteralPath $originalConfig -Algorithm SHA256).Hash -cne $receipt.originalSettingsSha256 -or
        (Get-FileHash -LiteralPath $qualifiedConfig -Algorithm SHA256).Hash -cne $receipt.qualifiedSettingsSha256) {
        throw 'MY_CLIENTS_OWNER_RECEIPT_OR_SETTINGS_DRIFT'
    }
    if ($UseAttestedOwnerConfiguration) { $clientSettings = $qualifiedConfig }
}
$env:ZEKA_MY_CLIENTS_CLIENT_SETTINGS_FILE = $clientSettings
$images = [ordered]@{}
foreach ($service in @('auth','gateway','frontend','client')) {
    if ($service -eq 'client' -and $Enrollment) {
        # The initial sign-ins use only Auth. An unresolvable image keeps Client from starting in this stage.
        $imageId = 'sha256:' + ('0' * 64)
    } else {
        $tag = if ($service -eq 'client' -and $ExpectedClientImage) {
            $ExpectedClientImage
        } elseif ($service -eq 'frontend') {
            "zeka-my-clients-frontend:$FixtureId"
        } else { "zeka-my-clients-$service-exact:$FixtureId" }
        $format = '{{.Id}}|{{index .Config.Labels "com.diliwo.zeka.my-clients"}}'
        $result = Invoke-LocalDocker @('image','inspect',$tag,'--format',$format)
        $imageId, $label = $result -split '\|',2
        if ($imageId -cnotmatch '^sha256:[a-f0-9]{64}$' -or $label -cne $FixtureId) {
            throw "MY_CLIENTS_IMAGE_REJECTED ($service)"
        }
        if ($service -eq 'client' -and $ExpectedClientImage -and $imageId -cne $ExpectedClientImage) {
            throw 'MY_CLIENTS_EXACT_IMAGE_REJECTED'
        }
        $images[$service] = $imageId
    }
    [Environment]::SetEnvironmentVariable("ZEKA_MY_CLIENTS_$($service.ToUpperInvariant())_IMAGE",$imageId,'Process')
}
$actualApps = @(Invoke-LocalDocker @('ps','-a','--filter',"label=com.docker.compose.project=$project",
    '--format','{{.ID}}|{{.Label "com.docker.compose.service"}}'))
$previousClient = $null
foreach ($entry in $actualApps) {
    $id, $service = $entry -split '\|',2
    if (!$images.Contains($service)) { continue }
    $expectedImage = if ($service -eq 'client' -and $transition) { $PreviousClientImage } else { $images[$service] }
    if ((Invoke-LocalDocker @('container','inspect',$id,'--format','{{.Image}}')) -cne $expectedImage) {
        throw "MY_CLIENTS_EXISTING_IMAGE_DRIFT ($service)"
    }
    if ($service -eq 'client') {
        $expectedConfig = if (!$transition) { $clientSettings } elseif ($UseAttestedOwnerConfiguration) {
            $originalConfig
        } else { $qualifiedConfig }
        if ((Get-ObservedClientMount $id) -cne (Get-FixtureSettingsMount $expectedConfig)) {
            throw 'MY_CLIENTS_EXISTING_SETTINGS_MOUNT_REJECTED'
        }
        $previousClient = $id
    }
}
if ($transition) {
    $identityFormat = '{{.Name}}|{{.State.Status}}|{{len .HostConfig.PortBindings}}|{{len .NetworkSettings.Networks}}|{{range .NetworkSettings.Networks}}{{.NetworkID}}{{end}}'
    if (!$previousClient -or
        (Invoke-LocalDocker @('container','inspect',$previousClient,'--format',$identityFormat)) -cne
            "/$project-client-1|running|0|1|$($state.internalNetworkId)") {
        throw 'MY_CLIENTS_EXISTING_CLIENT_TARGET_REJECTED'
    }
}
if (!$Enrollment -and !(Test-Path -LiteralPath (Join-Path $root 'synthetic-cohort.json') -PathType Leaf)) {
    throw 'MY_CLIENTS_SYNTHETIC_COHORT_NOT_SEALED'
}
$compose = @('compose','--project-name',$project,'--file',$composeFile)
Invoke-LocalDocker ($compose + @('config','--quiet')) | Out-Null
if ($transition) {
    Invoke-LocalDocker ($compose + @('up','-d','--no-deps','client')) | Out-Null
} else {
    foreach ($service in $images.Keys) {
        Invoke-LocalDocker ($compose + @('up','-d','--no-recreate','--no-deps',$service)) | Out-Null
    }
}
if (!$transition) {
    Wait-FixtureHttps "https://auth.$($zone):8443/.well-known/jwks.json"
    Wait-FixtureHttps "https://auth.$($zone):8443/health/ready"
    Wait-FixtureHttps "https://gateway.$($zone):8443/health/ready" "app.$($zone):24447"
}
if (!$Enrollment) {
    $liveClient = "$project-client-1"
    $format = '{{.Id}}|{{.Image}}|{{.State.Status}}|{{len .HostConfig.PortBindings}}|{{len .NetworkSettings.Networks}}|{{range .NetworkSettings.Networks}}{{.NetworkID}}{{end}}'
    $loaded = Invoke-LocalDocker @('container','inspect',$liveClient,'--format',$format)
    $id,$image,$status,$portCount,$networkCount,$networkId = $loaded -split '\|',6
    if ($id -cnotmatch '^[a-f0-9]{64}$' -or ($transition -and $id -ceq $previousClient) -or
        $image -cne $images.client -or $status -cne 'running' -or $portCount -cne '0' -or $networkCount -cne '1' -or
        $networkId -cne $state.internalNetworkId -or
        (Get-ObservedClientMount $id) -cne (Get-FixtureSettingsMount $clientSettings)) {
        throw 'MY_CLIENTS_LOADED_CLIENT_BINDING_REJECTED'
    }
    Wait-FixtureHttps "https://client.$($zone):8443/health/ready"
    "MY_CLIENTS_LOADED_CLIENT $id $image"
}
"MY_CLIENTS_APPLICATIONS_READY $project"
