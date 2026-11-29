# Runs the real seeder with protected synthetic files and exact in-process command doubles.
function Test-Mvp02Databases([string]$SourceRoot, [string]$PrivateRoot) {
    $ErrorActionPreference = 'Stop'
    $seed = Join-Path $SourceRoot 'Deployments/local-stack/beneficiary-lookup/Seed-BeneficiaryLookupData.ps1'
    $enrollment = Join-Path (Split-Path -Parent $seed) 'Enroll-BeneficiaryLookupSyntheticAccounts.cjs'
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $postgres = 'a' * 64
    $internal = 'b' * 64
    $edge = 'c' * 64
    $browser = 'd' * 64
    $engine = [Guid]::NewGuid().ToString('D')
    $credential = [Guid]::NewGuid().ToString('N')
    $revocationModes = @('revocation', 'wrong-browser-network', 'inactive-membership', 'foreign-suspension', 'wrong-restoration')
    $test = @{ Fault = $null }
    $oldExitCode = $global:LASTEXITCODE

    function Require-SeedCondition([bool]$Condition, [string]$Code) {
        if (!$Condition) {
            $test.Fault = $Code
            throw $Code
        }
    }

    function Set-SeedInputOwner([string]$Path) {
        # Elevated Windows runners can default new input ownership to Administrators.
        # Keep the inherited DACL and explicitly match the principal the seeder admits.
        $acl = Get-Acl -LiteralPath $Path
        if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $owner.Value) {
            $acl.SetOwner($owner)
            Set-Acl -LiteralPath $Path -AclObject $acl
        }
        $actual = (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier])
        Require-SeedCondition ($actual.Value -ceq $owner.Value) 'MVP02_TEST_FIXTURE_OWNER_MISMATCH'
    }

    function Write-SeedJson([string]$Path, $Value) {
        [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 10 -Compress))
        Set-SeedInputOwner $Path
    }

    function New-SeedFixture([string]$Mode) {
        $test.Mode = $Mode
        $test.Fault = $null
        $test.Sql = 0
        $test.Markers = [Collections.Generic.List[string]]::new()
        $test.Enrollment = 0
        $test.Id = [Guid]::NewGuid().ToString('N').Substring(0, 8)
        $test.Project = 'zeka-mvp02-' + $test.Id
        $test.Root = Join-Path $PrivateRoot $test.Project
        $test.PgName = $test.Project + '-postgres-1'
        $test.Binding = Join-Path $test.Root 'synthetic-beneficiary-bindings.json'
        Require-SeedCondition (!(Test-Path -LiteralPath $test.Root)) 'MVP02_TEST_FIXTURE_EXISTS'
        [IO.Directory]::CreateDirectory($test.Root) | Out-Null
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetOwner($owner)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in @($owner, $system)) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $sid, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
        }
        Set-Acl -LiteralPath $test.Root -AclObject $acl

        $receipt = @{
            project = $test.Project; fixtureId = $test.Id; engineId = $engine
            internalNetwork = $test.Project + '_internal'; internalNetworkId = $internal
            edgeNetwork = $test.Project + '_edge'; edgeNetworkId = $edge
            containers = @($postgres.Substring(0, 12) + '|' + $test.PgName)
        }
        switch ($Mode) {
            'wrong-receipt' { $receipt.project = 'other-fixture' }
            'no-postgres-receipt' { $receipt.containers = @() }
            'short-postgres-receipt' { $receipt.containers = @('malformed|' + $test.PgName) }
            'invalid-engine-id' { $receipt.engineId = 'malformed' }
        }
        Write-SeedJson (Join-Path $test.Root 'infrastructure.json') $receipt

        $databaseRoot = Join-Path $test.Root 'database'
        [IO.Directory]::CreateDirectory($databaseRoot) | Out-Null
        Set-SeedInputOwner $databaseRoot
        foreach ($service in 'auth', 'client') {
            $directory = Join-Path $databaseRoot $service
            [IO.Directory]::CreateDirectory($directory) | Out-Null
            Set-SeedInputOwner $directory
            $key = if ($service -eq 'auth') { 'Default' } else { 'ClientApiConnection' }
            $role = if ($Mode -eq 'wrong-role') { 'wrong_role' } else { "zeka_$($service)_runtime" }
            $value = if ($Mode -eq 'short-credential') { 'fixture' } else { $credential }
            $settings = "Host=postgres;Port=5432;Database=zeka_m1_$service;Username=$role;Password=$value;Pooling=false;Include Error Detail=false"
            Write-SeedJson (Join-Path $directory 'database.LocalStack.json') @{ ConnectionStrings = @{ $key = $settings } }
        }
        $test.Accounts = @{
            project = $test.Project
            ownerA = @{ subjectId = [Guid]::NewGuid(); organisationId = [Guid]::NewGuid(); membershipId = [Guid]::NewGuid() }
            ownerB = @{ subjectId = [Guid]::NewGuid(); organisationId = [Guid]::NewGuid(); membershipId = [Guid]::NewGuid() }
            assigned = @{ subjectId = [Guid]::NewGuid() }
        }
        $test.Assigned = [Guid]::NewGuid().ToString('D')
        if ($Mode -eq 'duplicate-binding') { $test.Accounts.ownerB.subjectId = $test.Accounts.ownerA.subjectId }
        if ($Mode -eq 'wrong-binding') { $test.Accounts.project = 'other-fixture' }
        Write-SeedJson (Join-Path $test.Root 'synthetic-auth-bindings.json') $test.Accounts
        Write-SeedJson (Join-Path $test.Root 'synthetic-accounts.json') @{ project = $test.Project }
        if ($Mode -in ($revocationModes + @('complete-already', 'invalid-browser', 'wrong-assigned-org'))) {
            $organisation = if ($Mode -eq 'wrong-assigned-org') { [Guid]::NewGuid() } else { $test.Accounts.ownerA.organisationId }
            Write-SeedJson $test.Binding @{ project = $test.Project; assignedMembershipId = $test.Assigned; assigned = @{ organisationId = $organisation } }
        }
    }

    function Invoke-SeedRoleDouble([string[]]$ArgumentList, [object[]]$Payload) {
        Require-SeedCondition ($ArgumentList.Count -eq 12 -and $ArgumentList[4] -ceq $postgres -and
            ($ArgumentList[5..7] -join ' ') -ceq 'sh -eu -c' -and $ArgumentList[8] -clike '*-v VERBOSITY=sqlstate' -and
            $ArgumentList[9] -ceq 'mvp02') 'MVP02_TEST_SQL_COMMAND'
        $test.Sql++
        $service = if ($test.Sql -eq 2 -or ($test.Sql -ge 4 -and $test.Mode -notin $revocationModes)) { 'client' } else { 'auth' }
        $role = "zeka_$($service)_runtime"
        $database = "zeka_m1_$service"
        Require-SeedCondition ($ArgumentList[10] -ceq $role -and $ArgumentList[11] -ceq $database) 'MVP02_TEST_SQL_TARGET'
        Require-SeedCondition ($Payload.Count -eq 1 -and $Payload[0].StartsWith($credential + [char]10) -and
            $Payload[0].Contains("current_database() <> '$database' OR session_user <> '$role' OR current_user <> '$role'") -and
            $Payload[0].Contains('NOT (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole OR rolreplication)') -and
            $Payload[0].EndsWith('COMMIT;' + [char]10)) 'MVP02_TEST_SQL_GUARD'
        $readOnly = $Payload[0].StartsWith($credential + [char]10 + 'BEGIN READ ONLY;')
        if ($test.Sql -le 2) {
            Require-SeedCondition ($readOnly -and $Payload[0].Contains("json_build_object('accepted', true)")) 'MVP02_TEST_PROBE_NOT_READ_ONLY'
            switch ($test.Mode) {
                'invalid-probe' { return '{"accepted":false}' }
                'invalid-shape' { return @('{}','{}') }
                'sql-error' { $global:LASTEXITCODE = 3; return @('ERROR: P5201', 'sensitive fixture detail canary') }
            }
            return '{"accepted":true}'
        }
        if ($test.Mode -in $revocationModes) {
            Require-SeedCondition ($readOnly -eq ($test.Sql -in @(3,5,6,8)) -and
                $Payload[0].Contains($test.Assigned)) 'MVP02_TEST_REVOCATION_SCOPE'
            switch ($test.Sql) {
                3 {
                    if ($test.Mode -eq 'inactive-membership') { return '{"status":2,"version":1,"unsuspended":false}' }
                    return '{"status":1,"version":1,"unsuspended":true}'
                }
                4 { return '{"status":2,"version":2}' }
                5 { return '{"status":2,"version":2,"ownedSuspension":true}' }
                6 {
                    if ($test.Mode -eq 'foreign-suspension') { return '{"status":2,"version":3,"ownedSuspension":false}' }
                    return '{"status":2,"version":2,"ownedSuspension":true}'
                }
                7 { return '{"status":1,"version":3}' }
                8 {
                    if ($test.Mode -eq 'wrong-restoration') { return '{"status":2,"version":3,"unsuspended":false}' }
                    return '{"status":1,"version":3,"unsuspended":true}'
                }
                default { Require-SeedCondition $false 'MVP02_TEST_UNEXPECTED_REVOCATION_SQL' }
            }
        }
        Require-SeedCondition (!$readOnly) 'MVP02_TEST_SEED_NOT_WRITABLE'
        if ($test.Sql -eq 3) {
            Require-SeedCondition ($Payload[0].Contains([string]$test.Accounts.assigned.subjectId) -and
                $Payload[0].Contains('INSERT INTO public."OrganisationMemberships"')) 'MVP02_TEST_MEMBERSHIP_SCOPE'
            return (@{ membershipId = $test.Assigned } | ConvertTo-Json -Compress)
        }
        $alpha = $test.Sql -eq 4
        $group = if ($alpha) { 'Alpha' } else { 'Beta' }
        $organisation = if ($alpha) { $test.Accounts.ownerA.organisationId } else { $test.Accounts.ownerB.organisationId }
        Require-SeedCondition ($test.Sql -in @(4,5) -and $Payload[0].Contains([string]$organisation) -and
            ($Payload[0].Contains('INSERT INTO public."SocialCases"') -eq $alpha)) 'MVP02_TEST_BENEFICIARY_SCOPE'
        $last = if ($alpha -and $test.Mode -ne 'wrong-cardinality') { 21 } else { 0 }
        $items = @(0..$last | ForEach-Object {
            @{ beneficiaryId = $test.Sql * 100 + $_; displayName = 'Mvp02lookup {0}{1:d2}' -f $group, $_ }
        })
        return (@{ beneficiaries = $items } | ConvertTo-Json -Depth 5 -Compress)
    }

    function docker {
        $global:LASTEXITCODE = 0
        if (($args -join ' ') -ceq 'context show') {
            if ($test.Mode -eq 'wrong-context') { return 'other-context' }
            return 'default'
        }
        Require-SeedCondition ($args.Count -ge 3 -and $args[0] -ceq '--context' -and $args[1] -ceq 'default') 'MVP02_TEST_UNSCOPED_DOCKER'
        switch ($args[2]) {
            'context' {
                Require-SeedCondition (($args -join '|') -ceq '--context|default|context|inspect|default|--format|{{.Endpoints.docker.Host}}') 'MVP02_TEST_PIPE_COMMAND'
                if ($test.Mode -eq 'wrong-pipe') { return 'other-pipe' }
                return 'npipe:////./pipe/docker_engine'
            }
            'info' {
                Require-SeedCondition (($args -join '|') -ceq '--context|default|info|--format|{{.ID}}') 'MVP02_TEST_ENGINE_COMMAND'
                if ($test.Mode -eq 'wrong-engine') { return [Guid]::Empty.ToString('D') }
                return $engine
            }
            'network' {
                Require-SeedCondition ($args.Count -eq 7 -and $args[3] -ceq 'inspect' -and $args[4] -ceq '--format' -and
                    $args[6] -ceq ($test.Project + '_internal')) 'MVP02_TEST_NETWORK_COMMAND'
                if ($test.Mode -eq 'wrong-network') { return "$internal false $($test.Id)" }
                return "$internal true $($test.Id)"
            }
            'inspect' {
                Require-SeedCondition ($args.Count -eq 6 -and $args[3] -ceq '--format') 'MVP02_TEST_INSPECT_COMMAND'
                if ($args[5] -ceq $test.PgName) {
                    if ($test.Mode -eq 'wrong-postgres') { return "$postgres $($test.Project) postgres healthy 1 $internal 1" }
                    return "$postgres $($test.Project) postgres healthy 1 $internal 0"
                }
                Require-SeedCondition ($args[5] -ceq $browser) 'MVP02_TEST_BROWSER_ID'
                $admittedEdge = if ($test.Mode -eq 'wrong-browser-network') { $internal } else { $edge }
                return "$browser true 1 $admittedEdge $($test.Project) browser-witness ZEK-52"
            }
            'exec' {
                if ($args[3] -ceq '-i') { return Invoke-SeedRoleDouble $args @($input) }
                Require-SeedCondition ($test.Mode -in $revocationModes -and $args[3] -ceq $browser) 'MVP02_TEST_MARKER_SCOPE'
                $marker = if ($args[4] -ceq 'test') {
                    Require-SeedCondition ($args.Count -eq 7 -and $args[5] -ceq '-f') 'MVP02_TEST_MARKER_READ'
                    $args[6]
                } else {
                    Require-SeedCondition ($args.Count -eq 10 -and ($args[4..6] -join ' ') -ceq 'sh -eu -c' -and
                        $args[7] -ceq 'set -C; printf "ok\n" > "$1"' -and $args[8] -ceq 'mvp02') 'MVP02_TEST_MARKER_WRITE'
                    $args[9]
                }
                Require-SeedCondition ($marker -cmatch '^/tmp/zeka-browser-control/membership-(revocation-ready|request-done|revoked|restored)$') 'MVP02_TEST_MARKER_PATH'
                $test.Markers.Add(($marker -split '/')[-1])
                return
            }
            default { Require-SeedCondition $false 'MVP02_TEST_UNEXPECTED_DOCKER_COMMAND' }
        }
    }

    function node {
        Require-SeedCondition ($args.Count -eq 3 -and $args[0] -ceq $enrollment -and $args[1] -ceq $test.Root -and
            $args[2] -ceq '--resume-after-owner-a-verification') 'MVP02_TEST_ENROLLMENT_SCOPE'
        $test.Enrollment++
        $global:LASTEXITCODE = if ($test.Mode -eq 'enrollment-error') { 1 } else { 0 }
    }

    function Invoke-SeedCase([string]$Mode, [string]$Expected, [string]$Failure = '', [hashtable]$Options = @{}) {
        New-SeedFixture $Mode
        $output = @()
        $caught = ''
        try { $output = @(& $seed -StateRoot $test.Root @Options) }
        catch { $caught = $_.Exception.Message }
        if ($test.Fault) { throw $test.Fault }
        if ($Expected) {
            $stage = if (!$caught) { 'none' }
            elseif ($caught -cmatch '^MVP02 synthetic seed stopped at (target|runtime-roles|enroll|auth-bindings|assigned-revocation-witness|auth-membership|client-alpha|client-beta|verify-and-record)\b') { $Matches[1] }
            else { 'outside-guard' }
            $failureCode = "MVP02_TEST_EXPECTED_SUCCESS_$Mode (stage $stage, SQL calls $($test.Sql))"
            Require-SeedCondition ($caught -ceq '' -and ($output -join '|') -ceq $Expected) $failureCode
        } else {
            Require-SeedCondition ($caught -ceq $Failure -and $output.Count -eq 0) "MVP02_TEST_EXPECTED_REFUSAL_$Mode"
            Require-SeedCondition (($Mode -in ($revocationModes + @('wrong-assigned-org','invalid-browser','complete-already')) -or
                !(Test-Path -LiteralPath $test.Binding))) "MVP02_TEST_PARTIAL_RECEIPT_$Mode"
        }
    }

    try {
        Invoke-SeedCase 'preflight' 'SYNTHETIC_SEED_TARGET_ADMITTED' -Options @{ PreflightOnly = $true }
        Require-SeedCondition ($test.Sql -eq 2 -and $test.Enrollment -eq 0 -and !(Test-Path -LiteralPath $test.Binding)) 'MVP02_TEST_PREFLIGHT_SIDE_EFFECT'
        Invoke-SeedCase 'seed' 'SYNTHETIC_SEED_READY' -Options @{ Enroll = $true; ResumeAfterOwnerAVerification = $true }
        $receipt = Get-Content -LiteralPath $test.Binding -Raw | ConvertFrom-Json -AsHashtable
        Require-SeedCondition ($test.Sql -eq 5 -and $test.Enrollment -eq 1 -and $receipt.project -ceq $test.Project -and
            $receipt.ownerA.items.Count -eq 20 -and $receipt.ownerA.all.Count -eq 22 -and $receipt.ownerA.hasMore -and
            $receipt.ownerB.items.Count -eq 1 -and !$receipt.ownerB.hasMore -and
            $receipt.assigned.items[0].beneficiaryId -eq $receipt.ownerA.items[0].beneficiaryId -and
            $receipt.assigned.denied.beneficiaryId -eq $receipt.ownerA.items[1].beneficiaryId -and
            $receipt.assignedMembershipId -ceq $test.Assigned) 'MVP02_TEST_SEED_READBACK'
        Invoke-SeedCase 'revocation' 'SYNTHETIC_MEMBERSHIP_RESTORED|SYNTHETIC_REVOCATION_ROUND_TRIP_READY' -Options @{ RevocationWitnessContainer = $browser }
        Require-SeedCondition ($test.Sql -eq 8 -and ($test.Markers -join '|') -ceq
            'membership-revocation-ready|membership-revoked|membership-request-done|membership-restored') 'MVP02_TEST_REVOCATION_ORDER'
        foreach ($mode in 'wrong-receipt', 'no-postgres-receipt', 'short-postgres-receipt', 'invalid-engine-id',
            'wrong-context', 'wrong-pipe', 'wrong-engine', 'wrong-network', 'wrong-postgres') {
            Invoke-SeedCase $mode '' 'MVP02 synthetic seed stopped at target'
            Require-SeedCondition ($test.Sql -eq 0) "MVP02_TEST_SQL_AFTER_TARGET_REFUSAL_$mode"
        }
        foreach ($mode in 'wrong-role', 'short-credential', 'invalid-probe', 'invalid-shape') {
            Invoke-SeedCase $mode '' 'MVP02 synthetic seed stopped at runtime-roles'
        }
        Invoke-SeedCase 'sql-error' '' 'MVP02 synthetic seed stopped at runtime-roles (PostgreSQL execution failed 3 (P5201))'
        Invoke-SeedCase 'enrollment-error' '' 'MVP02 synthetic seed stopped at enroll' -Options @{ Enroll = $true; ResumeAfterOwnerAVerification = $true }
        Require-SeedCondition ($test.Sql -eq 2 -and $test.Enrollment -eq 1) 'MVP02_TEST_SEED_AFTER_ENROLLMENT_FAILURE'
        foreach ($mode in 'wrong-binding', 'duplicate-binding', 'complete-already') {
            Invoke-SeedCase $mode '' 'MVP02 synthetic seed stopped at auth-bindings'
            Require-SeedCondition ($test.Sql -eq 2) "MVP02_TEST_SEED_AFTER_BINDING_REFUSAL_$mode"
        }
        Invoke-SeedCase 'wrong-assigned-org' '' 'MVP02 synthetic seed stopped at assigned-revocation-witness' -Options @{ RevocationWitnessContainer = $browser }
        Invoke-SeedCase 'invalid-browser' '' 'MVP02 synthetic seed stopped at assigned-revocation-witness' -Options @{ RevocationWitnessContainer = 'not-full-id' }
        foreach ($case in @(@('wrong-browser-network',2,0), @('inactive-membership',3,1),
            @('foreign-suspension',6,3), @('wrong-restoration',8,3))) {
            Invoke-SeedCase $case[0] '' 'MVP02 synthetic seed stopped at assigned-revocation-witness' -Options @{ RevocationWitnessContainer = $browser }
            Require-SeedCondition ($test.Sql -eq $case[1] -and $test.Markers.Count -eq $case[2] -and
                $test.Markers -cnotcontains 'membership-restored') "MVP02_TEST_REVOCATION_SIDE_EFFECT_$($case[0])"
        }
        Invoke-SeedCase 'conflicting-options' '' 'Choose a single fixture operation' -Options @{ Enroll = $true; PreflightOnly = $true }
        Require-SeedCondition ($test.Sql -eq 0 -and $test.Enrollment -eq 0) 'MVP02_TEST_CONFLICTING_OPTIONS_SIDE_EFFECT'
        Invoke-SeedCase 'wrong-cardinality' '' 'MVP02 synthetic seed stopped at verify-and-record'
        Test-Mvp02DatabaseInitialization -SourceRoot $SourceRoot -PrivateRoot $PrivateRoot
    } finally {
        $global:LASTEXITCODE = $oldExitCode
    }
}


# Exercises the initializer after admission without replacing any CLI guard or starting a container.
function Test-Mvp02DatabaseInitialization([string]$SourceRoot, [string]$PrivateRoot) {
    $ErrorActionPreference = 'Stop'
    $state = @{ internalNetwork = $null; initialisationId = [Guid]::NewGuid().ToString('D') }
    $bootstrap = Join-Path $SourceRoot 'Deployments/database'
    $image = 'sha256:' + ('d' * 64)
    $source = 'e' * 40
    $engine = [Guid]::NewGuid().ToString('D')
    $initialization = @{ Fault = $null }
    $previousExitCode = $global:LASTEXITCODE

    function Require-InitializationCondition([bool]$Condition, [string]$Code) {
        if (!$Condition) {
            $initialization.Fault = $Code
            throw $Code
        }
    }

    function Get-W3MountSource([string]$WindowsPath) {
        $inside = ([IO.Path]::GetFullPath($WindowsPath)).StartsWith($initialization.Root + '\', [StringComparison]::OrdinalIgnoreCase)
        $bootstrapInputs = @((Join-Path $bootstrap 'bootstrap-auth-roles.sql'), (Join-Path $bootstrap 'bootstrap-client-roles.sql'))
        Require-InitializationCondition ($inside -or $WindowsPath -cin $bootstrapInputs) 'MVP02_TEST_SETUP_OUTSIDE_MOUNT'
        return @{ DaemonPath = $WindowsPath.Replace('\', '/') }
    }

    function Initialize-W3Diagnostics([string]$Directory, [string]$FixtureId, [string]$EngineId) {
        Require-InitializationCondition ($Directory -ceq (Join-Path $initialization.Db 'diagnostics') -and
            $FixtureId -ceq $initialization.Project -and $EngineId -ceq $engine) 'MVP02_TEST_SETUP_DIAGNOSTICS'
    }

    function docker {
        $initialization.Calls++
        $service = if ($initialization.Calls -eq 1) { 'auth' } else { 'client' }
        $serviceRoot = Join-Path $initialization.Db $service
        $results = Join-Path $serviceRoot 'results'
        $flags = @('--context', 'default', 'run', '--name', "$($initialization.Project)-bootstrap-$service",
            '--network', $state.internalNetwork, '--label', "com.diliwo.zeka.mvp02=$($initialization.Id)", '--cap-drop', 'ALL',
            '--security-opt', 'no-new-privileges=true', '--read-only', '--tmpfs', '/tmp:rw,noexec,nosuid,nodev,size=64m',
            '--log-driver', 'none')
        $mounts = [ordered]@{
            '/run/secrets/admin-password' = Join-Path $initialization.Root 'postgres-admin'
            '/run/setup/request.json' = Join-Path $serviceRoot 'request.json'
            '/run/secrets/migrator-password' = Join-Path $serviceRoot 'migrator-password'
            '/run/secrets/runtime-password' = Join-Path $serviceRoot 'runtime-password'
            '/run/secrets/runtime-config.json' = Join-Path $serviceRoot 'database.LocalStack.json'
            "/run/source/bootstrap-$service-roles.sql" = Join-Path $bootstrap "bootstrap-$service-roles.sql"
            '/run/results' = $results
        }
        foreach ($entry in $mounts.GetEnumerator()) {
            $suffix = if ($entry.Key -ceq '/run/results') { '' } else { ',readonly' }
            $flags += @('--mount', "type=bind,src=$($entry.Value.Replace('\', '/')),dst=$($entry.Key)$suffix")
        }
        $flags += $image
        Require-InitializationCondition ($initialization.Calls -le 2 -and ($args -join '|') -ceq ($flags -join '|')) 'MVP02_TEST_SETUP_COMMAND'

        $request = Get-Content -LiteralPath $mounts['/run/setup/request.json'] -Raw | ConvertFrom-Json -AsHashtable
        $cluster = if ($service -eq 'auth') { $null } else { '42' }
        Require-InitializationCondition ($request.Project -ceq 'zeka-m1' -and $request.Service -ceq $service -and
            $request.SourceCommit -ceq $source -and $request.InitializationId -ceq $state.initialisationId -and
            $request.ClusterId -ceq $cluster -and !$request.Completed) 'MVP02_TEST_SETUP_REQUEST_BINDING'
        $runtime = [IO.File]::ReadAllText($mounts['/run/secrets/runtime-password'])
        $migrator = [IO.File]::ReadAllText($mounts['/run/secrets/migrator-password'])
        $configuration = Get-Content -LiteralPath $mounts['/run/secrets/runtime-config.json'] -Raw | ConvertFrom-Json -AsHashtable
        $key = if ($service -eq 'auth') { 'Default' } else { 'ClientApiConnection' }
        $connection = [Data.Common.DbConnectionStringBuilder]::new()
        $connection.psbase.ConnectionString = $configuration.ConnectionStrings[$key]
        Require-InitializationCondition ($runtime -cmatch '^[A-F0-9]{64}$' -and $migrator -cmatch '^[A-F0-9]{64}$' -and
            $runtime -cne $migrator -and $connection['Host'] -ceq 'postgres' -and $connection['Port'] -eq 5432 -and
            $connection['Database'] -ceq "zeka_m1_$service" -and $connection['Username'] -ceq "zeka_$($service)_runtime" -and
            $connection['Password'] -ceq $runtime -and $connection['Pooling'] -ceq 'false' -and
            $connection['Include Error Detail'] -ceq 'false') 'MVP02_TEST_SETUP_CONFIGURATION'

        $global:LASTEXITCODE = 0
        if ($initialization.Mode -eq 'missing-result') { return }
        if ($initialization.Mode -eq 'nonzero-native') { $global:LASTEXITCODE = 3 }
        $returned = @{ service = $service; status = 'INITIALIZED'; stage = 'RUNNER'; code = 'READY'; clusterId = '42'; sqlState = 'P5201' }
        if ($initialization.Mode -eq 'foreign-cluster' -and $service -eq 'client') { $returned.clusterId = '43' }
        if ($initialization.Mode -eq 'unsafe-result') {
            $returned.service = 'foreign'
            $returned.stage = 'not safe to print'
            $returned.code = 'not safe to print'
            $returned.sqlState = 'not safe to print'
        }
        [IO.File]::WriteAllText((Join-Path $results 'result.json'), ($returned | ConvertTo-Json -Compress))
    }

    try {
        $init = Join-Path $SourceRoot 'Deployments/local-stack/beneficiary-lookup/Initialize-BeneficiaryLookupDatabases.ps1'
        # Values satisfy the original argument types only. Dot source defines functions and performs no setup.
        . $init -FixtureId '00000000' -SetupImage $image -SetupSource $source
        Require-InitializationCondition ($null -eq $initialization.Calls) 'MVP02_TEST_DOT_SOURCE_PERFORMED_SETUP'
        $cases = @(
            @{ Name = 'initialize'; Calls = 2; ReceiptCount = 2; Failure = '' }
            @{ Name = 'missing-result'; Calls = 1; ReceiptCount = 0; Failure = 'ZEK52_DATABASE_RESULT_ABSENT (auth native 0)' }
            @{ Name = 'nonzero-native'; Calls = 1; ReceiptCount = 1; Failure = 'ZEK52_DATABASE_SETUP_NOT_ADMITTED (auth)' }
            @{ Name = 'foreign-cluster'; Calls = 2; ReceiptCount = 2; Failure = 'ZEK52_DATABASE_SETUP_NOT_ADMITTED (client)' }
            @{ Name = 'unsafe-result'; Calls = 1; ReceiptCount = 1; Failure = 'ZEK52_DATABASE_SETUP_NOT_ADMITTED (auth)' }
        )
        foreach ($case in $cases) {
            $initialization.Mode = $case.Name
            $initialization.Id = [Guid]::NewGuid().ToString('N').Substring(0, 8)
            $initialization.Project = 'zeka-mvp02-' + $initialization.Id
            $initialization.Root = Join-Path $PrivateRoot $initialization.Project
            $initialization.Db = Join-Path $initialization.Root 'database'
            $initialization.Calls = 0
            $state.internalNetwork = $initialization.Project + '_internal'
            Require-InitializationCondition (!(Test-Path -LiteralPath $initialization.Root)) 'MVP02_TEST_SETUP_FIXTURE_EXISTS'
            $output = [Collections.Generic.List[string]]::new()
            $caught = ''
            $invocation = @{
                FixtureId = $initialization.Id; Engine = $engine; State = $state
                SetupImage = $image; SetupSource = $source; BootstrapRoot = $bootstrap
                PrivateRoot = $initialization.Root; PrivateDatabase = $initialization.Db
            }
            try { Invoke-Mvp02DatabaseSetup @invocation | ForEach-Object { $output.Add($_) } }
            catch { $caught = $_.Exception.Message }
            if ($initialization.Fault) { throw $initialization.Fault }
            Require-InitializationCondition ($caught -ceq $case.Failure -and $initialization.Calls -eq $case.Calls) "MVP02_TEST_SETUP_CASE_$($case.Name)"
            $complete = $output -ccontains 'ZEK52_DATABASES_INITIALIZED'
            Require-InitializationCondition ($complete -eq ($case.Name -eq 'initialize') -and
                $output.Count -eq ($case.ReceiptCount + [int]$complete)) "MVP02_TEST_SETUP_RESULT_COUNT_$($case.Name)"
            if ($case.ReceiptCount -gt 0) {
                $receipt = $output[0] | ConvertFrom-Json -AsHashtable
                Require-InitializationCondition ($receipt.service -ceq 'auth' -and $receipt.status -ceq 'INITIALIZED') 'MVP02_TEST_SETUP_RECEIPT_IDENTITY'
                if ($case.Name -eq 'unsafe-result') {
                    Require-InitializationCondition ($receipt.stage -ceq 'UNKNOWN' -and $receipt.code -ceq 'UNKNOWN' -and
                        $null -eq $receipt.sqlState) 'MVP02_TEST_SETUP_UNSAFE_RECEIPT'
                }
            }
        }
    } finally {
        $global:LASTEXITCODE = $previousExitCode
    }
}
