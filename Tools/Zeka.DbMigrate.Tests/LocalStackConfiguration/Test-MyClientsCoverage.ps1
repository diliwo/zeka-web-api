#requires -Version 7.4

function Assert-MyClientsCoverage([bool]$Condition, [string]$Case) {
    if (!$Condition) { throw "MY_CLIENTS_TEST_FAILED ($Case)" }
}

function Assert-MyClientsCoverageRefusal([string]$Code, [scriptblock]$Action) {
    try { $null = & $Action }
    catch {
        $message = $_.Exception.Message
        $matchesCode = $message -match ('(?<![A-Z_])' + [regex]::Escape($Code) + '(?![A-Z_])')
        Assert-MyClientsCoverage $matchesCode "expected-$Code"
        return $message
    }
    throw "MY_CLIENTS_TEST_EXPECTED_REFUSAL ($Code)"
}

function Initialize-MyClientsCoverageOwnership {
    if ('Zeka.Tests.MyClientsCoverageOwnership' -as [type]) { return }

    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Zeka.Tests
{
    public static class MyClientsCoverageOwnership
    {
        private const int TokenOwnerInformation = 4;
        private const int SecurityImpersonation = 2;
        private const int TokenImpersonation = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeTokenOwner
        {
            public IntPtr Sid;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateTokenEx(SafeAccessTokenHandle existingToken,
            uint desiredAccess, IntPtr tokenAttributes, int impersonationLevel,
            int tokenType, out IntPtr duplicate);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetTokenInformation(SafeAccessTokenHandle token,
            int informationClass, ref NativeTokenOwner owner, uint informationLength);

        public static void Run(Action action)
        {
            using var before = WindowsIdentity.GetCurrent();
            var user = before.User;
            var defaultOwner = before.Owner;
            if (user is null || defaultOwner is null)
                throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_IDENTITY_UNAVAILABLE");

            try
            {
                using var original = WindowsIdentity.GetCurrent(TokenAccessLevels.Query |
                    TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate | TokenAccessLevels.AdjustDefault);
                if (!user.Equals(original.User) || !defaultOwner.Equals(original.Owner))
                    throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_IDENTITY_DRIFT");

                if (!DuplicateTokenEx(original.AccessToken, 0, IntPtr.Zero, SecurityImpersonation,
                    TokenImpersonation, out var handle))
                    throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_DUPLICATE_FAILED (" +
                        Marshal.GetLastWin32Error() + ")");

                using var duplicate = new SafeAccessTokenHandle(handle);
                SetFileOwner(duplicate, user);
                WindowsIdentity.RunImpersonated(duplicate, () =>
                {
                    using var current = WindowsIdentity.GetCurrent();
                    if (!user.Equals(current.User) || !user.Equals(current.Owner))
                        throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_SCOPE_REJECTED");

                    action();
                });
            }
            finally
            {
                using var after = WindowsIdentity.GetCurrent();
                if (!user.Equals(after.User) || !defaultOwner.Equals(after.Owner) ||
                    after.ImpersonationLevel != before.ImpersonationLevel)
                    throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_RESTORE_REJECTED");
            }
        }

        private static void SetFileOwner(SafeAccessTokenHandle duplicate, SecurityIdentifier user)
        {
            var binary = new byte[user.BinaryLength];
            user.GetBinaryForm(binary, 0);
            var buffer = Marshal.AllocHGlobal(binary.Length);
            try
            {
                Marshal.Copy(binary, 0, buffer, binary.Length);
                var owner = new NativeTokenOwner { Sid = buffer };
                if (!SetTokenInformation(duplicate, TokenOwnerInformation, ref owner,
                    (uint)Marshal.SizeOf<NativeTokenOwner>()))
                    throw new InvalidOperationException("MY_CLIENTS_TEST_TOKEN_OWNER_FAILED (" +
                        Marshal.GetLastWin32Error() + ")");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
'@
}

function Assert-MyClientsCoverageAclRefusals([string]$FixtureRoot, [Security.Principal.WindowsIdentity]$Operator) {
    $testGroup = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $principal = [Security.Principal.WindowsPrincipal]::new($Operator)
    Assert-MyClientsCoverage ($Operator.User -ne $testGroup -and $principal.IsInRole($testGroup)) 'negative-acl-test-group'

    foreach ($case in @(
        @{ Name = 'wrong-owner'; Expected = $testGroup; Grants = @($testGroup, $system)
            OwnerMatch = $false; UnexpectedAllow = $false }
        @{ Name = 'untrusted-allow'; Expected = $Operator.User; Grants = @($Operator.User, $system, $testGroup)
            OwnerMatch = $true; UnexpectedAllow = $true }
    )) {
        # Each canary contains an empty object and has no descendants or fixture settings.
        $canary = Join-Path $FixtureRoot ($case.Name + '.json')
        [IO.File]::WriteAllText($canary, '{}')
        $acl = [Security.AccessControl.FileSecurity]::new()
        $acl.SetOwner($Operator.User)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in $case.Grants) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'Read', 'Allow'))
        }
        Set-Acl -LiteralPath $canary -AclObject $acl

        $actual = Get-Acl -LiteralPath $canary
        $sidType = [Security.Principal.SecurityIdentifier]
        $trusted = @($case.Expected.Value, $system.Value)
        $actualOwnerMatch = $actual.GetOwner($sidType) -eq $case.Expected
        $actualUnexpectedAllow = @($actual.GetAccessRules($true, $true, $sidType) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
        }).Count -gt 0
        Assert-MyClientsCoverage ($actualOwnerMatch -eq $case.OwnerMatch -and
            $actualUnexpectedAllow -eq $case.UnexpectedAllow) ($case.Name + '-exclusive-acl-predicate')

        & {
            $owner = [pscustomobject]@{ User = $case.Expected }
            $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_SETTINGS_ACL_REJECTED' {
                Assert-ProtectedSettingsEntry $canary $false
            }
        }
    }
}

function New-MyClientsCoveragePrivateDirectory([string]$Path, [Security.Principal.WindowsIdentity]$Operator) {
    Assert-MyClientsCoverage (!(Test-Path -LiteralPath $Path)) 'fresh-private-directory'
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetOwner($Operator.User)
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($Operator.User, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $security
}

function Write-MyClientsCoverageJson([string]$Path, $Value) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 12))
}

function Assert-MyClientsCoverageScanTarget([string[]]$Arguments, [string]$Deployment, [string]$ScenarioRoot) {
    Assert-MyClientsCoverage ($Arguments.Count -eq 3 -and $Arguments[0] -ceq 'analyze' -and
        $Arguments[1] -ceq 'secrets') 'scoped-secret-scan-command'
    $fullPath = [IO.Path]::GetFullPath($Arguments[2])
    $roots = foreach ($root in @($Deployment, $ScenarioRoot)) {
        [IO.Path]::GetFullPath($root).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    }
    $admitted = @($roots | Where-Object { $fullPath.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })
    Assert-MyClientsCoverage ($admitted.Count -eq 1 -and (Test-Path -LiteralPath $fullPath -PathType Leaf)) 'scoped-secret-scan-path'
}

function Test-MyClientsFixturePlanCoverage(
    [string]$Deployment, [string]$ScenarioRoot, [Security.Principal.WindowsIdentity]$Operator
) {
    $fixtureId = 'c561a2d3'
    $project = "zeka-my-clients-$fixtureId"
    $zone = "$fixtureId.my-clients.zeka-m1.test"
    $owner = $Operator
    $templates = Join-Path $Deployment 'beneficiary-lookup'
    $setupDeployment = $Deployment
    $encoding = [Text.UTF8Encoding]::new($false)
    $scanState = @{ Refuse = $false }

    function sonar {
        Assert-MyClientsCoverageScanTarget $args $Deployment $ScenarioRoot
        $global:LASTEXITCODE = if ($scanState.Refuse) {1} else {0}
        if (!$scanState.Refuse) { 'No secrets found' }
    }

    . (Join-Path $Deployment 'my-clients/New-MyClientsFixture.ps1') -FixtureId $fixtureId -Stage Infrastructure
    $plan = Join-Path $ScenarioRoot 'generated-plan'

    New-PrivateDirectory $plan
    Assert-PrivateDirectory $plan
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_PLAN_ALREADY_EXISTS' { New-PrivateDirectory $plan }
    $infra = Resolve-FixtureTemplate 'Start-BeneficiaryLookupInfrastructure.ps1' 'Start-MyClientsInfrastructure.ps1'
    $compose = Resolve-FixtureTemplate 'compose.infrastructure.yaml' 'compose.infrastructure.yaml'
    $tls = Resolve-FixtureTemplate 'New-BeneficiaryLookupTls.ps1' 'New-MyClientsTls.ps1'
    $settings = Resolve-FixtureTemplate 'Configure-BeneficiaryLookupApplications.ps1' 'Configure-MyClientsSettings.ps1'
    $database = Resolve-FixtureTemplate 'Initialize-BeneficiaryLookupDatabases.ps1' 'Initialize-MyClientsDatabases.ps1'
    $tlsSource = Read-ScannedFixtureSource $tls
    $composeSource = Read-ScannedFixtureSource $compose
    Assert-MyClientsCoverage ([IO.Path]::GetDirectoryName($infra) -ceq $plan -and
        $tlsSource.Contains($zone) -and !$tlsSource.Contains('mvp02.zeka-m1.test') -and
        $composeSource.Contains('postgres@sha256:') -and $composeSource.Contains('rabbitmq@sha256:')) 'projected-private-fixture-templates'
    Assert-MyClientsCoverage ((Read-ScannedFixtureSource $settings).Contains("'my-clients'=") -and
        (Read-ScannedFixtureSource $database).Contains($setupDeployment)) 'settings-and-database-template-binding'
    Assert-MyClientsCoverage ((Resolve-FixtureTemplate 'New-BeneficiaryLookupTls.ps1' 'New-MyClientsTls.ps1') -ceq $tls) 'stable-template-readback'
    [IO.File]::AppendAllText($tls, ([char]10 + '# synthetic test drift'))
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_STAGED_PROFILE_DRIFT' {
        Resolve-FixtureTemplate 'New-BeneficiaryLookupTls.ps1' 'New-MyClientsTls.ps1'
    }
    $initialization = [guid]::NewGuid().ToString('D')
    $initializationReceipt = @{
        status = 'INITIALIZED'; service = 'auth'; database = 'zeka_m1_auth'; initializationId = $initialization
        clusterId = '7589000000000000000'; sourceCommit = 'a' * 40
    }
    Assert-MyClientsCoverage ((Get-MyClientsInstallationReceiptIdentity $initializationReceipt 'auth' $initialization) -ceq
        "7589000000000000000|$($initializationReceipt.sourceCommit)") 'bound-initialization-receipt-identity'
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_SETTINGS_INSTALLATION_RECEIPT_REJECTED' {
        Get-MyClientsInstallationReceiptIdentity $initializationReceipt 'client' $initialization
    }
    $scanState.Refuse = $true
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_SOURCE_SCAN_REJECTED' { Read-ScannedFixtureSource $settings }
}

function Test-MyClientsApplicationCoverage(
    [string]$Deployment, [string]$ScenarioRoot, [Security.Principal.WindowsIdentity]$Operator
) {
    $fixtureId = 'c561a2d4'
    $project = "zeka-my-clients-$fixtureId"
    $fixtureRoot = Join-Path $ScenarioRoot $project
    $owner = $Operator
    $zone = "$fixtureId.my-clients.zeka-m1.test"
    $jwks = "https://auth.$($zone):8443/.well-known/jwks.json"
    $gatewayReady = "https://gateway.$($zone):8443/health/ready"
    $clientId = 'd' * 64
    $clientPath = "D:\Coverage-Only\$project\settings\client.json"
    $expectedMount = "bind|/mnt/d/Coverage-Only/$project/settings/client.json|false"
    $calls = @{ Probes = [Collections.Generic.List[string]]::new(); Delay = 2; Waits = 0; Timeout = $false }

    New-MyClientsCoveragePrivateDirectory $fixtureRoot $Operator
    $settings = Join-Path $fixtureRoot 'settings/client.json'
    Write-MyClientsCoverageJson $settings @{}

    function Start-Sleep {
        param([int]$Seconds)
        Assert-MyClientsCoverage ($Seconds -eq 1) 'readiness-retry-interval'
        $calls.Waits++
    }

    function docker {
        $global:LASTEXITCODE = 0
        Assert-MyClientsCoverage (($args[0..1] -join ' ') -ceq '--context default') 'application-docker-context'
        $command = @($args | Select-Object -Skip 2)
        if ($command.Count -eq 5 -and ($command[0..3] -join '|') -ceq "container|inspect|$clientId|--format" -and
            $command[-1].Contains('/app/appsettings.LocalStack.json')) { return $expectedMount }
        $expected = @('exec', "$project-frontend-1", 'curl', '--noproxy', '*',
            '--cacert', '/run/secrets/fixture-ca.pem', '--max-time', '3', '--fail', '--silent', '--output', '/dev/null')
        if ($command[-1] -ceq $gatewayReady) { $expected += @('--header', "Host: app.$($zone):24447") }
        $expected += $command[-1]
        Assert-MyClientsCoverage (($command -join '|') -ceq ($expected -join '|') -and
            $command[-1] -cin @($jwks, $gatewayReady)) 'strict-curl-arguments-preserve-ca-and-host'
        $calls.Probes.Add($command[-1])
        if ($command[-1] -ceq $jwks -and ($calls.Timeout -or $calls.Delay -gt 0)) {
            $calls.Delay--
            $global:LASTEXITCODE = 7
            'synthetic connection unavailable'
        }
    }

    . (Join-Path $Deployment 'my-clients/Start-MyClientsApplications.ps1') -FixtureId $fixtureId
    Assert-ProtectedSettingsEntry $fixtureRoot $true
    Assert-ProtectedSettingsEntry ([IO.Path]::GetDirectoryName($settings)) $true
    Assert-ProtectedSettingsEntry $settings $false
    Assert-MyClientsCoverageAclRefusals $fixtureRoot $Operator
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_SETTINGS_PATH_REJECTED' { Assert-ProtectedSettingsEntry $settings $true }
    Assert-MyClientsCoverage ((Get-FixtureSettingsMount $clientPath) -ceq $expectedMount -and
        (Get-ObservedClientMount $clientId) -ceq $expectedMount) 'read-only-client-settings-mount'

    Wait-FixtureHttps $jwks
    Wait-FixtureHttps $gatewayReady "app.$($zone):24447"
    Assert-MyClientsCoverage ($calls.Waits -eq 2 -and
        ($calls.Probes -join '|') -ceq "$jwks|$jwks|$jwks|$gatewayReady") 'failed-readiness-retries-then-success'
    $calls.Probes.Clear()
    $calls.Waits = 0
    $calls.Timeout = $true
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_PRIVATE_HTTPS_NOT_READY' { Wait-FixtureHttps $jwks }
    Assert-MyClientsCoverage ($calls.Probes.Count -eq 15 -and $calls.Waits -eq 15 -and
        @($calls.Probes | Where-Object { $_ -cne $jwks }).Count -eq 0) 'bounded-readiness-native-exit'
}

function Test-MyClientsSeedCoverage(
    [string]$Deployment, [string]$ScenarioRoot, [string]$Engine, [Security.Principal.WindowsIdentity]$Operator
) {
    $fixtureId = 'c561a2d5'
    $fixtureProject = "zeka-my-clients-$fixtureId"
    $fixtureRoot = Join-Path $ScenarioRoot $fixtureProject
    $inside = $fixtureProject + '_internal'
    $networkId = 'b' * 64
    $instanceId = 'c' * 64
    $volumeName = $fixtureProject + '_postgres_data'
    $pgImage = 'sha256:07f76768a0c956d6e9bddbcdb3c2be7fd9fd45ee6174a26873f8219fccbad65d'
    $initialization = [guid]::NewGuid().ToString('D')
    $installer = 'a' * 40
    $cluster = '7589000000000000000'
    $alpha = [guid]::NewGuid().ToString('D')
    $beta = [guid]::NewGuid().ToString('D')
    $member = [guid]::NewGuid().ToString('D')
    $subject = [guid]::NewGuid().ToString('D')
    $alphaCompare = 'e' * 64
    $betaCompare = 'f' * 64
    $calls = @{ Sql = [Collections.Generic.List[string]]::new(); ForceNativeFailure = $false }
    $synthetic = @{}
    foreach ($role in @('zeka_auth_runtime', 'zeka_client_runtime', 'postgres')) {
        $synthetic[$role] = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    }

    New-MyClientsCoveragePrivateDirectory $fixtureRoot $Operator
    Write-MyClientsCoverageJson (Join-Path $fixtureRoot 'infrastructure.json') @{
        fixtureId = $fixtureId; project = $fixtureProject; engineId = $Engine; internalNetwork = $inside
        internalNetworkId = $networkId; initialisationId = $initialization
        containers = @("$($instanceId.Substring(0,12))|$fixtureProject-postgres-1")
    }
    foreach ($service in @('auth', 'client')) {
        $key = if ($service -ceq 'auth') {'Default'} else {'ClientApiConnection'}
        $deliveryRole = "zeka_$($service)_runtime"
        $settings = @{ConnectionStrings = @{}}
        $settings.ConnectionStrings[$key] = "Host=postgres;Port=5432;Database=zeka_m1_$service;Username=$deliveryRole;Password=$($synthetic[$deliveryRole]);"
        Write-MyClientsCoverageJson (Join-Path $fixtureRoot "database/$service/database.LocalStack.json") $settings
    }
    [IO.File]::WriteAllText((Join-Path $fixtureRoot 'postgres-admin'), $synthetic.postgres)
    $clientConfig = Join-Path $fixtureRoot 'settings/client.json'
    Write-MyClientsCoverageJson $clientConfig @{
        MyClientsSyntheticScope = @{
            Database = 'zeka_m1_client'; InitializationId = $initialization; InitializationSource = $installer
            Organisations = @(
                @{OrganisationId = $alpha; Fingerprint = $alphaCompare}
                @{OrganisationId = $beta; Fingerprint = $betaCompare}
            )
        }
    }
    $originalHash = (Get-FileHash -LiteralPath $clientConfig -Algorithm SHA256).Hash
    Write-MyClientsCoverageJson (Join-Path $fixtureRoot 'synthetic-cohort.json') @{
        project = $fixtureProject; clients = 7; workers = 3; cases = 9
        organisation = @{id = $alpha; name = 'My Clients Fixture Alpha'}
    }
    $enrollment = Join-Path $fixtureRoot "enrollment/$fixtureProject"
    Write-MyClientsCoverageJson (Join-Path $enrollment 'enrollment-result.json') @{
        native = 0; lines = @('ownerA enrollment passed', 'ownerB enrollment passed', 'assigned enrollment passed',
            'other enrollment passed', 'AUTH_BINDINGS_READY')
    }
    Write-MyClientsCoverageJson (Join-Path $enrollment 'synthetic-auth-bindings.json') @{
        project = $fixtureProject; ownerA = @{organisationId = $alpha; name = 'My Clients Fixture Alpha'
            subjectId = $subject; membershipId = $member }; ownerB = @{organisationId = $beta}
    }

    function sonar {
        Assert-MyClientsCoverageScanTarget $args $Deployment $ScenarioRoot
        $global:LASTEXITCODE = 0
        'No secrets found'
    }

    function docker {
        $global:LASTEXITCODE = 0
        if (($args -join ' ') -ceq 'context show') { return 'default' }
        Assert-MyClientsCoverage (($args[0..1] -join ' ') -ceq '--context default') 'seed-docker-context'
        $command = @($args | Select-Object -Skip 2)
        switch -CaseSensitive ($command[0]) {
            'context' {
                if (($command -join ' ') -ceq 'context inspect default --format {{.Endpoints.docker.Host}}') {
                    return 'npipe:////./pipe/docker_engine'
                }
            }
            'info' {
                if (($command -join ' ') -ceq 'info --format {{.ID}}') { return $Engine }
            }
            'network' {
                if ($command[1] -ceq 'inspect' -and $command[2] -ceq $inside) { return "$networkId|true|$fixtureId" }
            }
            'container' {
                if ($command[1] -ceq 'inspect' -and $command[2] -ceq "$fixtureProject-postgres-1") {
                    return "$instanceId|$pgImage|$fixtureProject|postgres|healthy|0|1|$networkId"
                }
                if ($command[1] -ceq 'inspect' -and $command[2] -ceq $instanceId -and $command[-1].Contains('.Mounts')) {
                    return "$volumeName|/var/lib/postgresql/data|true"
                }
            }
            'volume' {
                if ($command[1] -ceq 'inspect' -and $command[2] -ceq $volumeName) { return "$volumeName|local|$fixtureProject|postgres_data" }
            }
            'exec' {
                if (($command -join '|') -ceq "exec|--env|LC_ALL=C|$instanceId|sh|-eu|-c|cat /var/lib/postgresql/data/PG_VERSION; exec pg_controldata /var/lib/postgresql/data") {
                    return @('17', "Database system identifier: $cluster")
                }
                $allowedLauncher = 'IFS= read -r PGPASSWORD; export PGPASSWORD; exec psql -X -w -h 127.0.0.1 -p 5432 -U "$1" -d "$2" -Atq -v ON_ERROR_STOP=1 -v VERBOSITY=sqlstate'
                Assert-MyClientsCoverage ($command.Count -eq 10 -and
                    ($command[0..6] -join '|') -ceq "exec|-i|$instanceId|sh|-eu|-c|$allowedLauncher" -and
                    $command[7] -ceq 'my-clients') 'seed-sql-test-scope'
                $role = $command[8]
                $database = $command[9]
                $argumentText = $command -join [char]10
                $stdin = @($input)
                Assert-MyClientsCoverage ($stdin.Count -eq 1 -and $synthetic.Contains($role) -and
                    !$argumentText.Contains($synthetic[$role]) -and ([string]$stdin[0]).StartsWith(
                        $synthetic[$role] + [char]10 + 'BEGIN READ ONLY;' + [char]10, [StringComparison]::Ordinal)) 'native-role-credential-only-on-stdin'
                Assert-MyClientsCoverage (($database -ceq 'zeka_m1_auth' -and $role -ceq 'zeka_auth_runtime') -or
                    ($database -ceq 'zeka_m1_client' -and $role -cin @('zeka_client_runtime','postgres'))) 'native-role-database-binding'
                $sql = [string]$stdin[0]
                $calls.Sql.Add("$role/$database")
                if ($calls.ForceNativeFailure) {
                    $global:LASTEXITCODE = 9
                    return @('ERROR: P5301', ('synthetic suppressed row ' + $synthetic[$role]))
                }
                if ($sql.Contains("'activeOwner'")) { return '{"activeOwner":true}' }
                if ($sql.Contains("'ownerHasNoStaffProjection'")) {
                    $fingerprint = if ($sql.Contains($alpha)) { $alphaCompare } elseif ($sql.Contains($beta)) { $betaCompare }
                    else { throw 'MY_CLIENTS_TEST_COHORT_ORGANISATION_NOT_BOUND' }
                    return (@{fingerprint = $fingerprint; ownerHasNoStaffProjection = $true} | ConvertTo-Json -Compress)
                }
                if ($sql.Contains("'admitted'")) { return '{"admitted":true}' }
            }
        }
        throw 'MY_CLIENTS_TEST_UNEXPECTED_SEED_DOCKER_COMMAND'
    }

    . (Join-Path $Deployment 'my-clients/Seed-MyClientsData.ps1') -FixtureId $fixtureId
    $root = $fixtureRoot
    $owner = $Operator
    $project = $fixtureProject
    $network = $inside
    $proof = $initialization
    $clusterId = $cluster
    $installerSource = $installer
    $shortId = $instanceId.Substring(0,12)
    $marker = "my-clients-$fixtureId"
    $authDb = 'zeka_m1_auth'
    $clientDb = 'zeka_m1_client'
    $publicReceiptPath = Join-Path $root 'synthetic-cohort.json'
    $utf8 = [Text.UTF8Encoding]::new($false)
    $state = Read-PrivateJson (Join-Path $root 'infrastructure.json')
    $clientSettings = Read-PrivateJson $clientConfig

    $authDelivery = Join-Path $root 'database/auth/database.LocalStack.json'
    $validDelivery = [IO.File]::ReadAllText($authDelivery)
    [IO.File]::WriteAllText($authDelivery, $validDelivery.Replace('Username=zeka_auth_runtime', 'Username=zeka_client_runtime'))
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_DATABASE_DELIVERY_REJECTED' {
        Read-RoleCredential 'auth' 'Default' $authDb 'zeka_auth_runtime'
    }
    Assert-MyClientsCoverage ($calls.Sql.Count -eq 0) 'wrong-role-delivery-before-sql'
    [IO.File]::WriteAllText($authDelivery, $validDelivery)

    $authCredential = Read-RoleCredential 'auth' 'Default' $authDb 'zeka_auth_runtime'
    $clientCredential = Read-RoleCredential 'client' 'ClientApiConnection' $clientDb 'zeka_client_runtime'
    $adminCredential = [PSCredential]::new('postgres', (ConvertTo-SecureString $synthetic.postgres -AsPlainText -Force))
    Assert-MyClientsCoverage ($authCredential -is [PSCredential] -and $authCredential.UserName -ceq 'zeka_auth_runtime' -and
        $clientCredential -is [PSCredential] -and $clientCredential.UserName -ceq 'zeka_client_runtime') 'credential-role-is-typed'

    $targetProbe = "SELECT json_build_object('admitted', true);"
    $null = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_DATABASE_DELIVERY_REJECTED' {
        Invoke-FixtureSql $authDb 'zeka_auth_runtime' $clientCredential $targetProbe -ReadOnly
    }
    Assert-MyClientsCoverage ($calls.Sql.Count -eq 0) 'wrong-pscredential-role-refuses-before-sql'

    $calls.ForceNativeFailure = $true
    $failure = Assert-MyClientsCoverageRefusal 'MY_CLIENTS_PG_FAILED' {
        Invoke-FixtureSql $authDb 'zeka_auth_runtime' $authCredential $targetProbe -ReadOnly
    }
    Assert-MyClientsCoverage ($failure.Contains('native 9') -and $failure.Contains('P5301') -and
        !$failure.Contains('synthetic suppressed row') -and !$failure.Contains($synthetic.zeka_auth_runtime)) 'sqlstate-retained-credential-and-row-redacted'
    $calls.ForceNativeFailure = $false
    $calls.Sql.Clear()

    $receipt = New-AttestedOwnerConfiguration $clientConfig $enrollment
    $outputDirectory = Join-Path $root 'settings'
    $attestationPath = Join-Path $outputDirectory 'client.non-worker-owner.receipt.json'
    Assert-PrivatePath $attestationPath
    $attestation = [IO.File]::ReadAllText($attestationPath)
    $qualifier = Read-PrivateJson (Join-Path $outputDirectory 'client.non-worker-owner.json')
    Assert-MyClientsCoverage ($receipt -ceq 'MY_CLIENTS_NON_WORKER_OWNER_ATTESTED_READ_ONLY' -and $calls.Sql.Count -eq 4 -and
        (Get-FileHash -LiteralPath $clientConfig -Algorithm SHA256).Hash -ceq $originalHash -and
        $qualifier.MyClientsSyntheticScope.Organisations[0].NonWorkerOwner.MembershipId -ceq $member) 'attestation-success-and-original-config-preserved'
    foreach ($value in $synthetic.Values) {
        Assert-MyClientsCoverage (!$attestation.Contains($value)) 'attestation-receipt-no-role-credential'
    }

}

function Test-MyClientsCoverage([string]$SourceRoot, [string]$PrivateRoot) {
    $deployment = Join-Path $SourceRoot 'Deployments/local-stack'
    $engine = '0b62f5ec-15d9-4e4b-a450-817d52378eef'

    # Windows inherits the DACL but gets the owner of new entries from the creating token.
    # Keep the test thread on the same user and set only the duplicate's default owner.
    Initialize-MyClientsCoverageOwnership
    [Zeka.Tests.MyClientsCoverageOwnership]::Run([Action]{
        $operator = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            Assert-MyClientsCoverage ($operator.Owner -eq $operator.User) 'scratch-default-owner-is-current-user'
            foreach ($scenario in @('planner', 'applications', 'seed')) {
                $caseRoot = Join-Path $PrivateRoot ('my-clients-' + $scenario)
                New-MyClientsCoveragePrivateDirectory $caseRoot $operator
                switch ($scenario) {
                    'planner' { Test-MyClientsFixturePlanCoverage $deployment $caseRoot $operator }
                    'applications' { Test-MyClientsApplicationCoverage $deployment $caseRoot $operator }
                    'seed' { Test-MyClientsSeedCoverage $deployment $caseRoot $engine $operator }
                }
            }
        } finally { $operator.Dispose() }
    })
}
