#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}$')][string]$FixtureId,
    [switch]$Enrollment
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

$rootAcl = Get-Acl -LiteralPath $root
if ($owner.Name -ine 'DILI_LP\herve' -or !$rootAcl.AreAccessRulesProtected -or
    $rootAcl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
    ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (docker context show) -cne 'default' -or $LASTEXITCODE -ne 0 -or
    (Invoke-LocalDocker @('info','--format','{{.ID}}')) -cne $engine) {
    throw 'MY_CLIENTS_WORKSTATION_REJECTED'
}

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
$images = [ordered]@{}
foreach ($service in @('auth','gateway','frontend','client')) {
    if ($service -eq 'client' -and $Enrollment) {
        # The initial sign-ins use only Auth. An unresolvable image keeps Client from starting in this stage.
        $imageId = 'sha256:' + ('0' * 64)
    } else {
        $tag = if ($service -eq 'frontend') { "zeka-my-clients-frontend:$FixtureId" } else { "zeka-my-clients-$service-exact:$FixtureId" }
        $format = '{{.Id}}|{{index .Config.Labels "com.diliwo.zeka.my-clients"}}'
        $result = Invoke-LocalDocker @('image','inspect',$tag,'--format',$format)
        $imageId, $label = $result -split '\|',2
        if ($imageId -cnotmatch '^sha256:[a-f0-9]{64}$' -or $label -cne $FixtureId) {
            throw "MY_CLIENTS_IMAGE_REJECTED ($service)"
        }
        $images[$service] = $imageId
    }
    [Environment]::SetEnvironmentVariable("ZEKA_MY_CLIENTS_$($service.ToUpperInvariant())_IMAGE",$imageId,'Process')
}
$actualApps = @(Invoke-LocalDocker @('ps','-a','--filter',"label=com.docker.compose.project=$project",
    '--format','{{.ID}}|{{.Label "com.docker.compose.service"}}'))
foreach ($entry in $actualApps) {
    $id, $service = $entry -split '\|',2
    if ($images.Contains($service) -and (Invoke-LocalDocker @('container','inspect',$id,'--format','{{.Image}}')) -cne $images[$service]) {
        throw "MY_CLIENTS_EXISTING_IMAGE_DRIFT ($service)"
    }
}
if (!$Enrollment -and !(Test-Path -LiteralPath (Join-Path $root 'synthetic-cohort.json') -PathType Leaf)) {
    throw 'MY_CLIENTS_SYNTHETIC_COHORT_NOT_SEALED'
}
$compose = @('compose','--project-name',$project,'--file',$composeFile)
Invoke-LocalDocker ($compose + @('config','--quiet')) | Out-Null
foreach ($service in $images.Keys) {
    Invoke-LocalDocker ($compose + @('up','-d','--no-recreate','--no-deps',$service)) | Out-Null
}
function Wait-FixtureHttps([string]$Url, [string]$HostHeader) {
    $args = @('exec',"$project-frontend-1",'curl','--noproxy','*','--cacert','/run/secrets/fixture-ca.pem',
        '--max-time','3','--fail','--silent','--output','/dev/null')
    if ($HostHeader) { $args += @('--header',"Host: $HostHeader") }
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        $discard = @(& docker --context default @args $Url 2>&1)
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 1
    }
    throw "MY_CLIENTS_PRIVATE_HTTPS_NOT_READY ($Url)"
}
Wait-FixtureHttps "https://auth.$($zone):8443/.well-known/jwks.json"
Wait-FixtureHttps "https://auth.$($zone):8443/health/ready"
Wait-FixtureHttps "https://gateway.$($zone):8443/health/ready" "app.$($zone):24447"
if (!$Enrollment) { Wait-FixtureHttps "https://client.$($zone):8443/health/ready" }
"MY_CLIENTS_APPLICATIONS_READY $project"
