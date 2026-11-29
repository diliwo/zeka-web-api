#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'

function Assert-Mvp02([bool]$Actual, [string]$Scenario) {
    if (!$Actual) { throw "MVP02_TEST_FAILED ($Scenario)" }
}

function Assert-Mvp02Refused([string]$Code, [scriptblock]$Action) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message.StartsWith($Code, [StringComparison]::Ordinal)) { return }
        throw
    }
    throw "MVP02_TEST_EXPECTED_REFUSAL ($Code)"
}

function Test-Mvp02ApplicationSetup([string]$SourceRoot, [string]$PrivateRoot) {
    $source = Join-Path $SourceRoot 'Deployments/local-stack/beneficiary-lookup'
    $id = 'ad492f10'
    $project = "zeka-mvp02-$id"
    $root = Join-Path $PrivateRoot $project
    $ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $image = 'sha256:' + ('1' * 64)
    $scenario = @{
        Mutations=[Collections.Generic.List[string]]::new()
        Started=[Collections.Generic.List[string]]::new()
        Probes=[Collections.Generic.List[string]]::new()
        Overlap=$true; Drift=$false; WrongNetwork=$false
    }

    # These native command doubles are scoped to the test. Unexpected calls fail.
    function docker {
        $global:LASTEXITCODE = 0
        if (($args -join ' ') -ceq 'context show') { return 'default' }
        Assert-Mvp02 ($args[0] -ceq '--context' -and $args[1] -ceq 'default') 'docker_context'
        $argv = @($args | Select-Object -Skip 2)
        switch ($argv[0]) {
            'info' { return '0b62f5ec-15d9-4e4b-a450-817d52378eef' }
            'volume' { return 'unrelated-volume|unrelated-project' }
            'ps' {
                if ($argv -notcontains '--filter') { return 'unrelated-container|unrelated-project' }
                if ($argv -contains '-a') {
                    if (($argv -join ' ').Contains('.Label')) { return 'synthetic-auth|auth' }
                    return 'synthetic-auth|synthetic-auth|running|'
                }
                return @('first|database|Up (healthy)|5432/tcp', 'second|broker|Up (healthy)|5672/tcp')
            }
            'network' {
                switch ($argv[1]) {
                    'ls' {
                        if ($argv[-1] -ceq '{{.ID}}') { return 'unrelated-bridge' }
                        return 'unrelated-network|unrelated-project'
                    }
                    'inspect' {
                        switch ($argv[2]) {
                            '--format' { return '172.18.0.0/16' }
                            ($project + '_internal') {
                                if ($scenario.WrongNetwork) { return "inside|$id|false" }
                                return "inside|$id|true"
                            }
                            ($project + '_edge') { return "outside|$id|false" }
                            'zek27-validation-mail-20261117' {
                                return '32b2e1aee9b98f1617d870825b6290c07353a841efea8ef5334779ec4358e095|true'
                            }
                        }
                    }
                    'create' {
                        $scenario.Mutations.Add('network create')
                        Assert-Mvp02 ($argv[-2] -ceq "com.diliwo.zeka.mvp02=$id" -and $argv -contains 'bridge') 'network_label'
                        if ($argv[-1] -ceq $project + '_internal') {
                            Assert-Mvp02 ($argv -contains '--internal' -and $argv -contains '10.248.52.0/28') 'internal_bridge'
                            return 'inside'
                        }
                        Assert-Mvp02 ($argv[-1] -ceq $project + '_edge' -and $argv -notcontains '--internal' -and
                            $argv -contains '10.248.53.0/28') 'edge_bridge'
                        return 'outside'
                    }
                }
            }
            'container' {
                if ($argv[2] -ceq 'mailpit') {
                    return '5ada0dbc45a999a652cf7fc9dc5aaa917ba25db368de7987486be8875876ff2f|healthy|["mailpit"]'
                }
                if ($argv[2] -cin @("$project-postgres-1", "$project-rabbitmq-1")) { return "$project|running|healthy" }
                if ($argv[2] -ceq 'synthetic-auth') {
                    if ($scenario.Drift) { return 'sha256:' + ('2' * 64) }
                    return $image
                }
            }
            'image' {
                Assert-Mvp02 ($argv[2] -cmatch "^zeka-mvp02-(auth-exact|client-exact|gateway-exact|frontend):$id$") 'scoped_image'
                return "$image|$id"
            }
            'compose' {
                Assert-Mvp02 ($argv[1] -ceq '--project-name' -and $argv[2] -ceq $project -and $argv[3] -ceq '--file') 'compose_target'
                if ($argv[5] -ceq 'config' -and $argv[6] -ceq '--quiet') { return }
                Assert-Mvp02 ($argv[5] -ceq 'up' -and $argv -contains '--no-recreate') 'safe_compose_start'
                if ($argv -contains '--wait') {
                    Assert-Mvp02 (($argv[-2..-1] -join ',') -ceq 'postgres,rabbitmq') 'infrastructure_services'
                    $scenario.Mutations.Add('infrastructure up')
                } else {
                    Assert-Mvp02 ($argv -contains '--no-deps') 'application_only'
                    $scenario.Started.Add($argv[-1])
                }
                return
            }
            'exec' {
                Assert-Mvp02 ($argv[1] -ceq "$project-frontend-1" -and $argv[2] -ceq 'curl' -and
                    $argv -contains '--cacert' -and $argv -notcontains '-k' -and $argv -contains '--noproxy') 'strict_private_https'
                if ($argv[-1] -match '^https://gateway\.') {
                    Assert-Mvp02 ($argv -contains 'Host: app.mvp02.zeka-m1.test:24446') 'gateway_host'
                }
                $scenario.Probes.Add($argv[-1])
                return
            }
        }
        throw 'MVP02_UNEXPECTED_DOCKER_REQUEST'
    }

    function rdctl {
        $global:LASTEXITCODE = 0
        Assert-Mvp02 (($args -join ' ') -ceq 'shell ip -4 route show table main') 'read_only_daemon_route'
        '10.70.0.0/16 dev eth0'
    }

    function Get-NetRoute {
        param([string]$AddressFamily)
        Assert-Mvp02 ($AddressFamily -ceq 'IPv4') 'read_only_windows_route'
        [pscustomobject]@{DestinationPrefix='0.0.0.0/0'}
        if ($scenario.Overlap) { [pscustomobject]@{DestinationPrefix='10.248.52.8/29'} }
        else { [pscustomobject]@{DestinationPrefix='10.73.1.0/24'} }
    }

    foreach ($name in @('Start-BeneficiaryLookupInfrastructure','New-BeneficiaryLookupTls','Configure-BeneficiaryLookupApplications','Start-BeneficiaryLookupApplications')) {
        . (Join-Path $source ($name + '.ps1')) -FixtureId $id
    }
    $infra = { Start-Mvp02FixtureInfrastructure -FixtureId $id -PrivateRoot $root -OwnerSid $ownerSid }
    Assert-Mvp02Refused 'ZEK52_NETWORK_RANGE_OCCUPIED' $infra
    Assert-Mvp02 (!(Test-Path -LiteralPath $root) -and $scenario.Mutations.Count -eq 0) 'reject_overlap_before_writes'
    $scenario.Overlap = $false
    $state = & $infra | ConvertFrom-Json -AsHashtable
    Assert-Mvp02 (($scenario.Mutations -join ',') -ceq 'network create,network create,infrastructure up' -and
        $state.project -ceq $project -and $state.internalNetworkId -ceq 'inside' -and $state.edgeNetworkId -ceq 'outside') 'infrastructure_receipt'
    $acl = Get-Acl -LiteralPath $root
    $grants = @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | ForEach-Object {$_.IdentityReference.Value})
    Assert-Mvp02 ($acl.AreAccessRulesProtected -and $grants.Count -eq 2 -and $grants -contains $ownerSid.Value -and
        $grants -contains 'S-1-5-18') 'private_fixture_acl'
    Assert-Mvp02Refused 'ZEK52_FIXTURE_ALREADY_EXISTS' $infra

    $ssl = 'C:\Program Files\Git\usr\bin\openssl.exe'
    $tls = { New-Mvp02FixtureTls -FixtureId $id -PrivateRoot $root -OpenSsl $ssl }
    $certs = & $tls | ConvertFrom-Json -AsHashtable
    $caPath = Join-Path $root 'tls/ca.pem'
    $ca = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem([IO.File]::ReadAllText($caPath))
    try {
        Assert-Mvp02 ($certs.signingKeyId -cmatch '^[A-Za-z0-9_-]{43}$' -and
            ($certs.serverCertificates.name -join ',') -ceq 'auth.mvp02.zeka-m1.test,client.mvp02.zeka-m1.test,gateway.mvp02.zeka-m1.test,app.mvp02.zeka-m1.test' -and
            $ca.Extensions['2.5.29.30'].Critical -and $ca.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256) -ceq $certs.caCertificateSha256) 'name_constrained_tls_receipt'
    } finally { $ca.Dispose() }
    Assert-Mvp02Refused 'ZEK52_TLS_PREFLIGHT_REJECTED' $tls

    foreach ($service in @('auth','client')) {
        $folder = Join-Path $root "database/$service"
        [IO.Directory]::CreateDirectory($folder) | Out-Null
        $key = if ($service -ceq 'auth') {'Default'} else {'ClientApiConnection'}
        $config = @{ConnectionStrings=@{$key="Host=postgres;Port=5432;Database=zeka_m1_$service;Username=zeka_$($service)_runtime;"}}
        [IO.File]::WriteAllText((Join-Path $folder 'database.LocalStack.json'), ($config | ConvertTo-Json -Depth 4))
    }
    $configure = { Write-Mvp02ApplicationSettings -FixtureId $id -Root $root -DatabaseDirectory 'database' }
    $null = & $configure
    $settings = Join-Path $root 'settings'
    $auth = Get-Content -LiteralPath (Join-Path $settings 'auth.json') -Raw | ConvertFrom-Json
    $gateway = Get-Content -LiteralPath (Join-Path $settings 'gateway.json') -Raw | ConvertFrom-Json
    $ocelot = Get-Content -LiteralPath (Join-Path $settings 'ocelot.json') -Raw | ConvertFrom-Json
    Assert-Mvp02 ($auth.AuthenticationIssuer.ActiveKeyId -ceq $certs.signingKeyId -and
        $gateway.GatewayBrowserTransport.ClientDownstreamOrigin -ceq 'https://client.mvp02.zeka-m1.test:8443' -and
        @($ocelot.Routes).Count -eq 11 -and
        (Get-Item -LiteralPath (Join-Path $settings 'session-hash.key')).Length -eq 32) 'settings_bind_routes_and_signing_key'
    Assert-Mvp02Refused 'ZEK52_SETTINGS_ALREADY_EXIST' $configure

    $start = { Start-Mvp02FixtureApplications -FixtureId $id -Root $root }
    $scenario.WrongNetwork = $true
    Assert-Mvp02Refused 'ZEK52_APPLICATION_NETWORK_REJECTED' $start
    $scenario.WrongNetwork = $false
    $scenario.Drift = $true
    Assert-Mvp02Refused 'ZEK52_APPLICATION_EXISTING_IMAGE_DRIFT' $start
    $scenario.Drift = $false
    Assert-Mvp02 ($scenario.Started.Count -eq 0) 'application_gates_precede_start'
    $null = & $start
    Assert-Mvp02 (($scenario.Started -join ',') -ceq 'auth,gateway,frontend,client' -and $scenario.Probes.Count -eq 4 -and
        $scenario.Probes[0] -ceq 'https://auth.mvp02.zeka-m1.test:8443/.well-known/jwks.json') 'strict_health_and_jwks_startup'
}

$sourceRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$directory = [IO.Path]::GetFullPath($Directory)
if (Test-Path -LiteralPath $directory) { throw 'MVP02_COVERAGE_DIRECTORY_ALREADY_EXISTS' }
[IO.Directory]::CreateDirectory($directory) | Out-Null
$privateRoot = Join-Path $directory ('fixture-' + [Guid]::NewGuid().ToString('N'))
$owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
[IO.Directory]::CreateDirectory($privateRoot) | Out-Null
$security = [Security.AccessControl.DirectorySecurity]::new()
$security.SetOwner($owner)
$security.SetAccessRuleProtection($true,$false)
foreach ($sid in @($owner,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
}
Set-Acl -LiteralPath $privateRoot -AclObject $security

. (Join-Path $PSScriptRoot 'PowerShellLineCoverage.ps1')
$sources = @(
    'Configure-BeneficiaryLookupApplications.ps1', 'Initialize-BeneficiaryLookupDatabases.ps1', 'New-BeneficiaryLookupTls.ps1',
    'Seed-BeneficiaryLookupData.ps1', 'Start-BeneficiaryLookupApplications.ps1', 'Start-BeneficiaryLookupInfrastructure.ps1'
) | ForEach-Object { "Deployments/local-stack/beneficiary-lookup/$_" }
$myClientsSources = @(
    'New-MyClientsFixture.ps1', 'Seed-MyClientsData.ps1', 'Start-MyClientsApplications.ps1'
) | ForEach-Object { "Deployments/local-stack/my-clients/$_" }
$supportInputs = @(
    'Deployments/local-stack/beneficiary-lookup/compose.infrastructure.yaml'
    'Deployments/local-stack/my-clients/compose.applications.yaml'
    'Deployments/local-stack/my-clients/read-client-cohort.sql'
    'Deployments/local-stack/my-clients/seal-client-cohort.sql'
    'Tools/Zeka.DbMigrate.Tests/LocalStackConfiguration/Test-MyClientsCoverage.ps1'
)
try {
    foreach ($source in @($sources) + @($myClientsSources) + $supportInputs) {
        $null = @(sonar analyze secrets (Join-Path $sourceRoot $source) 2>&1)
        if ($LASTEXITCODE -ne 0) { throw 'MVP02_TEST_SOURCE_SCAN_REJECTED' }
    }
    $collector = @{
        SourceRoot=$sourceRoot; SourceFile=(@($sources) + @($myClientsSources))
        ReportFile=(Join-Path $directory 'beneficiary-lookup-coverage.xml')
        TestAction={
            Test-Mvp02ApplicationSetup -SourceRoot $sourceRoot -PrivateRoot $privateRoot
            $databaseTests = Join-Path $PSScriptRoot 'Test-BeneficiaryLookupDatabases.ps1'
            . $databaseTests
            Test-Mvp02Databases -SourceRoot $sourceRoot -PrivateRoot $privateRoot
            . (Join-Path $PSScriptRoot 'Test-MyClientsCoverage.ps1')
            Test-MyClientsCoverage -SourceRoot $sourceRoot -PrivateRoot $privateRoot
        }
    }
    $sourceHashes = Invoke-PowerShellLineCoverage @collector
    $coverage = [xml][IO.File]::ReadAllText($collector.ReportFile)
    foreach ($source in $myClientsSources) {
        $record = @($coverage.coverage.file | Where-Object { $_.path -ceq $source })
        if ($record.Count -ne 1 -or @($record.lineToCover | Where-Object { $_.covered -ceq 'true' }).Count -eq 0) {
            throw 'MY_CLIENTS_COVERAGE_EXECUTED_LINES_UNAVAILABLE'
        }
    }
    $revision = (git --no-optional-locks -C $sourceRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '^[a-f0-9]{40}$') { throw 'MVP02_TEST_SOURCE_IDENTITY_UNAVAILABLE' }
    [IO.File]::WriteAllText((Join-Path $directory 'beneficiary-lookup-source.json'),
        (@{revision=$revision;sources=@($sourceHashes)} | ConvertTo-Json -Depth 5))
    Write-Output 'MVP02 Windows synthetic configuration, TLS and private orchestration tests passed.'
    Write-Output 'My Clients Windows orchestration, attestation and bounded HTTPS retry fixtures passed.'
} finally {
    $verifiedDirectory = (Resolve-Path -LiteralPath $directory).ProviderPath
    $verifiedFixture = (Resolve-Path -LiteralPath $privateRoot).ProviderPath
    if ([IO.Path]::GetDirectoryName($verifiedFixture) -cne $verifiedDirectory -or
        [IO.Path]::GetFileName($verifiedFixture) -cnotmatch '^fixture-[a-f0-9]{32}$' -or
        ((Get-Item -LiteralPath $privateRoot).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'MVP02_TEST_FIXTURE_CLEANUP_PATH_REJECTED'
    }
    Remove-Item -LiteralPath $verifiedFixture -Recurse
}
