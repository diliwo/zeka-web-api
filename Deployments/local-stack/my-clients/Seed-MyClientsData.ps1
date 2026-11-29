#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}$')][string]$FixtureId,
    [ValidateRange(1,2147483647)][int]$EnrollmentAttempt = 1,
    [switch]$AttestNonWorkerOwner
)

$ErrorActionPreference = 'Stop'
$project = "zeka-my-clients-$FixtureId"
$zone = "$FixtureId.my-clients.zeka-m1.test"
$root = "D:\Workspace\ZekaLocal\$project"
$network = $project + '_internal'
$engine = '0b62f5ec-15d9-4e4b-a450-817d52378eef'
$authDb = 'zeka_m1_auth'
$clientDb = 'zeka_m1_client'
$marker = "my-clients-$FixtureId"
$helperImage = 'sha256:fa8b0f0ed2d19894c9d1dea4578bf6415b71f81d07f57b8b36ac81821fb07f05'
$owner = [Security.Principal.WindowsIdentity]::GetCurrent()
$publicReceiptPath = Join-Path $root 'synthetic-cohort.json'
$utf8 = [Text.UTF8Encoding]::new($false)
$stage = 'target'

function Assert-PrivatePath([string]$Path, [switch]$Directory) {
    if (![IO.Path]::IsPathFullyQualified($Path)) { throw 'MY_CLIENTS_PATH_OUTSIDE_FIXTURE' }
    $absolute = [IO.Path]::GetFullPath($Path)
    $prefix = $root + '\'
    if (![string]::Equals($absolute,$root,[StringComparison]::OrdinalIgnoreCase) -and
        !$absolute.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'MY_CLIENTS_PATH_OUTSIDE_FIXTURE'
    }
    $trusted = @($owner.User.Value,'S-1-5-18')
    $current = [IO.Path]::GetPathRoot($absolute)
    foreach ($component in [IO.Path]::GetRelativePath($current,$absolute).Split('\')) {
        $current = Join-Path $current $component
        $isRoot = [string]::Equals($current,$root,[StringComparison]::OrdinalIgnoreCase)
        $isTarget = [string]::Equals($current,$absolute,[StringComparison]::OrdinalIgnoreCase)
        $item = Get-Item -LiteralPath $current -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $item.PSIsContainer -ne (!$isTarget -or $Directory.IsPresent)) {
            throw 'MY_CLIENTS_PRIVATE_PATH_REJECTED'
        }
        if ($isRoot -or $current.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
            $acl = Get-Acl -LiteralPath $current
            if ($acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $owner.User -or
                ($isRoot -and !$acl.AreAccessRulesProtected) -or
                @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
                    $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
                }).Count -gt 0) { throw 'MY_CLIENTS_PRIVATE_PATH_REJECTED' }
        }
    }
}
function Write-NewPrivateFile([string]$Path,[string]$Value) {
    Assert-PrivatePath (Split-Path $Path -Parent) -Directory
    $bytes = $utf8.GetBytes($Value)
    try {
        $stream = [IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($bytes,0,$bytes.Length) }
        finally { $stream.Dispose() }
    } finally { [Security.Cryptography.CryptographicOperations]::ZeroMemory($bytes) }
    Assert-PrivatePath $Path
}
function Read-Scanned([string]$Path) {
    $probe = @(sonar analyze secrets $Path 2>&1) | Out-String
    if ($LASTEXITCODE -ne 0 -or $probe -notmatch 'No secrets found') { throw 'MY_CLIENTS_SOURCE_SCAN_REJECTED' }
    return [IO.File]::ReadAllText($Path)
}
function Read-PrivateJson([string]$Path) {
    Assert-PrivatePath $Path
    return ConvertFrom-Json -AsHashtable -InputObject ([IO.File]::ReadAllText($Path))
}
function Confirm-Guid([string]$Value) {
    $id = [guid]::Empty
    if (![guid]::TryParseExact($Value,'D',[ref]$id) -or $id -eq [guid]::Empty) { throw 'MY_CLIENTS_GUID_REJECTED' }
    return $id.ToString('D')
}
function Invoke-LocalDocker([string[]]$Arguments) {
    $output = @(& docker --context default @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "MY_CLIENTS_DOCKER_$($Arguments[0].ToUpperInvariant()) (native $LASTEXITCODE)" }
    return $output
}
function Confirm-DatabaseTarget {
    if ((docker context show) -cne 'default' -or $LASTEXITCODE -ne 0 -or
        (Invoke-LocalDocker @('context','inspect','default','--format','{{.Endpoints.docker.Host}}')) -cne
            'npipe:////./pipe/docker_engine' -or
        (Invoke-LocalDocker @('info','--format','{{.ID}}')) -cne $engine) {
        throw 'MY_CLIENTS_WORKSTATION_REJECTED'
    }
    if ((Invoke-LocalDocker @('network','inspect',$network,'--format','{{.Id}}|{{.Internal}}|{{index .Labels "com.diliwo.zeka.my-clients"}}')) -cne
        "$($state.internalNetworkId)|true|$FixtureId") { throw 'MY_CLIENTS_DATABASE_NETWORK_REJECTED' }
    $name = "$project-postgres-1"
    $pgImage = 'sha256:07f76768a0c956d6e9bddbcdb3c2be7fd9fd45ee6174a26873f8219fccbad65d'
    $format = '{{.Id}}|{{.Image}}|{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.docker.compose.service"}}|{{.State.Health.Status}}|{{len .HostConfig.PortBindings}}|{{len .NetworkSettings.Networks}}|{{range .NetworkSettings.Networks}}{{.NetworkID}}{{end}}'
    $line = Invoke-LocalDocker @('container','inspect',$name,'--format',$format)
    if ($line -cnotmatch ('^' + $shortId + '[0-9a-f]{52}\|' + [regex]::Escape("$pgImage|$project|postgres|healthy|0|1|$($state.internalNetworkId)") + '$')) {
        throw 'MY_CLIENTS_DATABASE_CONTAINER_REJECTED'
    }
    $target = ($line -split '\|',2)[0]
    $volume = $project + '_postgres_data'
    $volumeFormat = '{{.Name}}|{{.Driver}}|{{index .Labels "com.docker.compose.project"}}|{{index .Labels "com.docker.compose.volume"}}'
    if ((Invoke-LocalDocker @('volume','inspect',$volume,'--format',$volumeFormat)) -cne "$volume|local|$project|postgres_data") {
        throw 'MY_CLIENTS_DATABASE_VOLUME_REJECTED'
    }
    $mountFormat = '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}}|{{.Destination}}|{{.RW}}{{println}}{{end}}{{end}}'
    if ((Invoke-LocalDocker @('container','inspect',$target,'--format',$mountFormat) | Join-String -Separator '').Trim() -cne
        "$volume|/var/lib/postgresql/data|true") { throw 'MY_CLIENTS_DATABASE_MOUNT_REJECTED' }

    $control = @(Invoke-LocalDocker @('exec','--env','LC_ALL=C',$target,'sh','-eu','-c',
        'cat /var/lib/postgresql/data/PG_VERSION; exec pg_controldata /var/lib/postgresql/data'))
    $identifiers = [regex]::Matches(($control -join [char]10),'(?m)^Database system identifier:[ \t]+([0-9]{1,20})[ \t]*$')
    if ($control.Count -lt 2 -or $control[0] -cne '17' -or $identifiers.Count -ne 1 -or
        $identifiers[0].Groups[1].Value -cne $clusterId) { throw 'MY_CLIENTS_DATABASE_CONTROL_IDENTITY_REJECTED' }
    return $target
}
function Read-RoleCredential([string]$Service,[string]$ConnectionKey,[string]$Database,[string]$Role) {
    $settings = Read-PrivateJson (Join-Path $root "database\$Service\database.LocalStack.json")
    $connection = [Data.Common.DbConnectionStringBuilder]::new()
    $connection.psbase.ConnectionString = $settings.ConnectionStrings[$ConnectionKey]
    $value = [string]$connection['Password']
    try {
        if ($connection['Host'] -cne 'postgres' -or [int]$connection['Port'] -ne 5432 -or
            $connection['Database'] -cne $Database -or $connection['Username'] -cne $Role -or
            $value -cnotmatch '^[A-F0-9]{64}$') { throw 'MY_CLIENTS_DATABASE_DELIVERY_REJECTED' }
        return [PSCredential]::new($Role,(ConvertTo-SecureString -String $value -AsPlainText -Force))
    } finally {
        $value = $settings = $null
        $connection.Clear()
    }
}
function Invoke-FixtureSql([string]$Database,[string]$Role,[PSCredential]$Credential,[string]$Sql,[switch]$ReadOnly) {
    $target = Confirm-DatabaseTarget
    $service = switch -CaseSensitive ($Database) {
        'zeka_m1_auth' { 'auth' }
        'zeka_m1_client' { 'client' }
        default { throw 'MY_CLIENTS_DATABASE_NAME_REJECTED' }
    }
    if ($null -eq $Credential -or $Credential.UserName -cne $Role -or $Role -cnotin @('postgres', "zeka_${service}_runtime")) {
        throw 'MY_CLIENTS_DATABASE_DELIVERY_REJECTED'
    }
    $expectedIdentity = "zeka-m1-database/v1:$($proof):$($service):$installerSource"
    $authorityGuard = if ($Role -ceq 'postgres') {
        'NOT rolsuper OR (SELECT system_identifier::text FROM pg_control_system()) <> ''__CLUSTER__'''
    } else {
        'NOT rolcanlogin OR rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole OR rolreplication'
    }
    $guard = @'
DO $guard$
BEGIN
    IF current_database() <> '__DATABASE__' OR session_user <> '__ROLE__' OR current_user <> '__ROLE__'
       OR inet_server_addr() <> inet '127.0.0.1' OR inet_server_port() <> 5432
       OR current_setting('server_version_num')::int NOT BETWEEN 170000 AND 179999
       OR pg_catalog.shobj_description((SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database()),
            'pg_database') IS DISTINCT FROM '__DB_IDENTITY__'
       OR EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = current_user AND (__AUTHORITY__))
    THEN
        RAISE SQLSTATE 'P5301' USING MESSAGE = 'Synthetic authority boundary rejected';
    END IF;
END
$guard$;
'@
    $guard = $guard.Replace('__DATABASE__',$Database).Replace('__ROLE__',$Role).
        Replace('__AUTHORITY__',$authorityGuard).Replace('__CLUSTER__',$clusterId).Replace('__DB_IDENTITY__',$expectedIdentity)
    $begin = if ($ReadOnly) { 'BEGIN READ ONLY;' } else { 'BEGIN;' }
    $launcher = 'IFS= read -r PGPASSWORD; export PGPASSWORD; exec psql -X -w -h 127.0.0.1 -p 5432 -U "$1" -d "$2" -Atq -v ON_ERROR_STOP=1 -v VERBOSITY=sqlstate'
    try {
        $stdin = $Credential.GetNetworkCredential().Password + [char]10 + $begin + [char]10 +
            $guard + [char]10 + $Sql + [char]10 + 'COMMIT;' + [char]10
        $output = @($stdin | & docker --context default exec -i $target sh -eu -c $launcher my-clients $Role $Database 2>&1)
        $native = $LASTEXITCODE
        if ($native -ne 0) {
            $codes = @([regex]::Matches(($output | Out-String),'(?m)^(?:ERROR|FATAL|PANIC):\s*([A-Z0-9]{5})\s*$') |
                ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
            throw "MY_CLIENTS_PG_FAILED (native $native, SQLSTATE $($codes -join ','))"
        }
        $result = @($output | Where-Object { $_ -is [string] -and $_.StartsWith('{') })
        if ($result.Count -ne 1) { throw 'MY_CLIENTS_PG_RESULT_REJECTED' }
        return ConvertFrom-Json -AsHashtable -InputObject $result[0]
    } finally {
        $stdin = $Credential = $output = $null
    }
}
function Invoke-GenuineEnrollment([string]$Directory,[string]$HelperName) {
    $template = Join-Path (Split-Path $PSScriptRoot -Parent) 'beneficiary-lookup\Enroll-BeneficiaryLookupSyntheticAccounts.cjs'
    $source = (Read-Scanned $template).Replace('mvp02.zeka-m1.test',$zone).Replace('24446','24447').
        Replace('http://127.0.0.1:18025','http://mailpit:8025').Replace('mvp02','my-clients').
        Replace('MVP02 Fixture','My Clients Fixture').Replace('MVP02 synthetic','My Clients synthetic').
        Replace("['ownerA', 'ownerB', 'assigned']","['ownerA', 'ownerB', 'assigned', 'other']").
        Replace('(i === 2 || validGuid(account.idempotencyKey))','(i >= 2 || validGuid(account.idempotencyKey))')
    $source = [regex]::Replace($source,'(?m)^\s*options\.lookup = .*?127\.0\.0\.1.*?;\r?$','')
    if ($source.Contains('options.lookup') -or !$source.Contains("const mailpit = 'http://mailpit:8025'") -or
        !$source.Contains("'assigned', 'other'") -or !$source.Contains("https://app.$($zone):24447")) {
        throw 'MY_CLIENTS_ENROLLMENT_PROFILE_REJECTED'
    }
    $enrollmentRoot = Split-Path $Directory -Parent
    Assert-PrivatePath $root -Directory
    if (!(Get-Item -LiteralPath $enrollmentRoot -Force -ErrorAction SilentlyContinue)) {
        [IO.Directory]::CreateDirectory($enrollmentRoot) | Out-Null
    }
    Assert-PrivatePath $enrollmentRoot -Directory
    if (Get-Item -LiteralPath $Directory -Force -ErrorAction SilentlyContinue) { throw 'MY_CLIENTS_ENROLLMENT_ALREADY_EXISTS' }
    [IO.Directory]::CreateDirectory($Directory) | Out-Null
    Assert-PrivatePath $Directory -Directory
    $tlsDir = Join-Path $Directory 'tls'
    [IO.Directory]::CreateDirectory($tlsDir) | Out-Null
    Assert-PrivatePath $tlsDir -Directory
    $ca = Join-Path $root 'tls\ca.pem'
    Assert-PrivatePath $ca
    [IO.File]::Copy($ca,(Join-Path $tlsDir 'ca.pem'),$false)
    $runner = Join-Path $Directory 'enroll.cjs'
    Write-NewPrivateFile $runner $source
    $null = Read-Scanned $runner
    $arguments = @('run','--pull','never','--name',$HelperName,
        '--label',"com.diliwo.zeka.my-clients=$FixtureId",'--network',$network,'--read-only','--cap-drop','ALL',
        '--security-opt','no-new-privileges=true','--log-driver','none','--tmpfs','/tmp:rw,nosuid,nodev,size=64m',
        '--mount',"type=bind,src=$Directory,dst=/work/$project",'--user','0:0','--entrypoint','node',
        $helperImage,"/work/$project/enroll.cjs","/work/$project")
    $output = @(& docker --context default @arguments 2>&1)
    $native = $LASTEXITCODE
    $safeOutput = foreach ($entry in $output) {
        $line = [string]$entry
        if ($line -cmatch '^(AUTH_BINDINGS_READY|(?:ownerA|ownerB|assigned|other) enrollment passed)$' -or
            $line -cmatch '^My Clients synthetic enrollment stopped at (?:initialize|gateway-auth-preflight|mailpit-preflight|write-bindings|(?:ownerA|ownerB|assigned|other)/(?:registration|mail-verification|sign-in|organisation-creation))(?: \((?:Unexpected response [0-9]{3}, expected [0-9]{3}|[A-Z_0-9]+)\)){0,2}$') {
            $line
        }
    }
    Write-NewPrivateFile (Join-Path $Directory 'enrollment-result.json') (
        [ordered]@{native=$native;lines=@($safeOutput)} | ConvertTo-Json -Compress)
    if ($native -ne 0) { throw "MY_CLIENTS_ENROLLMENT_FAILED (native $native)" }
    if (@($safeOutput | Where-Object {$_ -ceq 'AUTH_BINDINGS_READY'}).Count -ne 1) {
        throw 'MY_CLIENTS_ENROLLMENT_RECEIPT_REJECTED'
    }
}

function Read-CohortSql([string]$OrganisationId,[string]$OwnerMembershipId) {
    return (Read-Scanned (Join-Path $PSScriptRoot 'read-client-cohort.sql')).
        Replace('__ORGANISATION__',$OrganisationId).Replace('__OWNER_MEMBERSHIP__',$OwnerMembershipId).
        Replace('__MARKER__',$marker)
}
function New-AttestedOwnerConfiguration([string]$OriginalSettingsPath,[string]$EnrollmentDirectory) {
    $cohort = Read-PrivateJson $publicReceiptPath
    $enrollment = Read-PrivateJson (Join-Path $EnrollmentDirectory 'enrollment-result.json')
    $bindings = Read-PrivateJson (Join-Path $EnrollmentDirectory 'synthetic-auth-bindings.json')
    if ($cohort.project -cne $project -or $bindings.project -cne $project -or $enrollment.native -ne 0 -or
        ($enrollment.lines -join '|') -cne 'ownerA enrollment passed|ownerB enrollment passed|assigned enrollment passed|other enrollment passed|AUTH_BINDINGS_READY' -or
        $cohort.clients -ne 7 -or $cohort.workers -ne 3 -or $cohort.cases -ne 9) {
        throw 'MY_CLIENTS_OWNER_FIXTURE_RECEIPTS_REJECTED'
    }
    $orgA = Confirm-Guid $bindings.ownerA.organisationId
    $orgB = Confirm-Guid $bindings.ownerB.organisationId
    $subject = Confirm-Guid $bindings.ownerA.subjectId
    $membership = Confirm-Guid $bindings.ownerA.membershipId
    if ($cohort.organisation.id -cne $orgA -or $orgA -ceq $orgB -or
        $cohort.organisation.name -cne 'My Clients Fixture Alpha' -or $bindings.ownerA.name -cne $cohort.organisation.name) {
        throw 'MY_CLIENTS_OWNER_ORGANISATION_REJECTED'
    }
    $scope = $clientSettings.MyClientsSyntheticScope
    if ($scope.Database -cne $clientDb -or $scope.InitializationId -cne $proof -or
        $scope.InitializationSource -cne $installerSource -or @($scope.Organisations).Count -ne 2 -or
        @($scope.Organisations | Where-Object {$_.Contains('NonWorkerOwner')}).Count -ne 0) {
        throw 'MY_CLIENTS_OWNER_PRIOR_SCOPE_REJECTED'
    }

    $authSql = @'
DO $fixture$
BEGIN
    PERFORM set_config('zeka.organisation_id', '__ORG_A__', true);
    IF zeka.current_organisation_id() IS DISTINCT FROM '__ORG_A__'::uuid THEN
        RAISE SQLSTATE 'P5306' USING MESSAGE = 'Synthetic Owner Auth scope rejected';
    END IF;
END
$fixture$;
SELECT json_build_object('activeOwner',
    (SELECT count(*) FROM public."OrganisationMemberships" m
     JOIN public."AspNetUsers" u ON u."Id" = m."UserId"
     JOIN public."Organisations" o ON o."Id" = m."OrganisationId"
     JOIN public."PermissionSets" p ON p."Id" = m."PermissionSetId"
     WHERE m."Id" = '__MEMBERSHIP__'::uuid AND m."UserId" = '__SUBJECT__'::uuid
       AND m."OrganisationId" = '__ORG_A__'::uuid AND m."Status" = 1
       AND m."JoinedAtUtc" <= statement_timestamp() AND m."EndedAtUtc" IS NULL AND m."SuspendedAtUtc" IS NULL
       AND o."Id" = '__ORG_A__'::uuid AND o."OwnerUserId" = m."UserId" AND o."Status" = 2
       AND o."DisplayName" = 'My Clients Fixture Alpha'
       AND u."EmailConfirmed" AND u."Status" = 2
       AND u."NormalizedEmail" ~ '^MY-CLIENTS-__FIXTURE__-OWNERA-[0-9A-F]{12}@EXAMPLE\.INVALID$'
       AND p."Id" = 'd8eceeeb-b796-4d77-92a5-6a11fab10a01'::uuid AND p."Code" = 'Owner' AND p."IsSystem") = 1);
'@
    $authSql = $authSql.Replace('__ORG_A__',$orgA).Replace('__SUBJECT__',$subject).
        Replace('__MEMBERSHIP__',$membership).Replace('__FIXTURE__',$FixtureId.ToUpperInvariant())
    $authenticated = Invoke-FixtureSql $authDb 'zeka_auth_runtime' $authCredential $authSql -ReadOnly
    if (!$authenticated.activeOwner) { throw 'MY_CLIENTS_OWNER_ACTIVE_MEMBERSHIP_REJECTED' }

    $seal = (Read-Scanned (Join-Path $PSScriptRoot 'seal-client-cohort.sql')).
        Replace('__ORG_A__',$orgA).Replace('__ORG_B__',$orgB).Replace('__MARKER__',$marker)
    if (!(Invoke-FixtureSql $clientDb 'postgres' $adminCredential $seal -ReadOnly).admitted) {
        throw 'MY_CLIENTS_OWNER_GLOBAL_COHORT_REJECTED'
    }
    $alphaScope = $null
    foreach ($organisationId in @($orgA,$orgB)) {
        $entries = @($scope.Organisations | Where-Object {$_.OrganisationId -ceq $organisationId})
        if ($entries.Count -ne 1 -or $entries[0].Fingerprint -cnotmatch '^[a-f0-9]{64}$') {
            throw 'MY_CLIENTS_OWNER_TENANT_SCOPE_REJECTED'
        }
        $observed = Invoke-FixtureSql $clientDb 'zeka_client_runtime' $clientCredential (Read-CohortSql $organisationId $membership) -ReadOnly
        if ($observed.fingerprint -cne $entries[0].Fingerprint -or !$observed.ownerHasNoStaffProjection) {
            throw 'MY_CLIENTS_OWNER_FINGERPRINT_OR_STAFF_CONFLICT'
        }
        if ($organisationId -ceq $orgA) { $alphaScope = $entries[0] }
    }

    $originalHash = (Get-FileHash -LiteralPath $OriginalSettingsPath -Algorithm SHA256).Hash
    $qualifiedPath = Join-Path $root 'settings\client.non-worker-owner.json'
    $receiptPath = Join-Path $root 'settings\client.non-worker-owner.receipt.json'
    if (Get-Item -LiteralPath $receiptPath -Force -ErrorAction SilentlyContinue) {
        throw 'MY_CLIENTS_OWNER_ATTESTATION_ALREADY_EXISTS'
    }
    $alphaScope.NonWorkerOwner = [ordered]@{SubjectId=$subject; MembershipId=$membership}
    Write-NewPrivateFile $qualifiedPath ($clientSettings | ConvertTo-Json -Depth 16)
    Assert-PrivatePath $OriginalSettingsPath
    if ((Get-FileHash -LiteralPath $OriginalSettingsPath -Algorithm SHA256).Hash -cne $originalHash) {
        throw 'MY_CLIENTS_OWNER_ORIGINAL_SETTINGS_DRIFT'
    }
    $qualified = Read-PrivateJson $qualifiedPath
    $confirmed = @($qualified.MyClientsSyntheticScope.Organisations | Where-Object {$_.OrganisationId -ceq $orgA})
    if ($confirmed.Count -ne 1 -or $confirmed[0].NonWorkerOwner.SubjectId -cne $subject -or
        $confirmed[0].NonWorkerOwner.MembershipId -cne $membership) {
        throw 'MY_CLIENTS_OWNER_SETTINGS_READBACK_REJECTED'
    }
    $receipt = [ordered]@{
        project=$project; initializationId=$proof; initializationSource=$installerSource
        alphaOrganisation=$orgA; activeOwner=$true; noStaffProjection=$true; fingerprintsMatch=$true
        originalSettingsSha256=$originalHash
        qualifiedSettingsSha256=(Get-FileHash -LiteralPath $qualifiedPath -Algorithm SHA256).Hash
    }
    Write-NewPrivateFile $receiptPath ($receipt | ConvertTo-Json -Depth 4)
    'MY_CLIENTS_NON_WORKER_OWNER_ATTESTED_READ_ONLY'
}

if ($MyInvocation.InvocationName -eq '.') { return }

$authCredential = $clientCredential = $adminCredential = $null
try {
    Assert-PrivatePath $root -Directory
    $sealedCohort = Test-Path -LiteralPath $publicReceiptPath -PathType Leaf
    if ($owner.Name -ine 'DILI_LP\herve' -or $sealedCohort -ne $AttestNonWorkerOwner.IsPresent) {
        throw 'MY_CLIENTS_FIXTURE_STATE_REJECTED'
    }
    $statePath = Join-Path $root 'infrastructure.json'
    Assert-PrivatePath $statePath
    $state = ConvertFrom-Json -AsHashtable -InputObject (Read-Scanned $statePath)
    if ($state.project -cne $project -or $state.fixtureId -cne $FixtureId -or
        $state.engineId -cne $engine -or $state.internalNetwork -cne $network -or
        $state.internalNetworkId -cnotmatch '^[a-f0-9]{64}$') { throw 'MY_CLIENTS_STATE_REJECTED' }
    $proof = Confirm-Guid $state.initialisationId
    $rows = @($state.containers | Where-Object { ($_ -split '\|',4)[1] -ceq "$project-postgres-1" })
    if ($rows.Count -ne 1) { throw 'MY_CLIENTS_DATABASE_RECEIPT_REJECTED' }
    $shortId = ($rows[0] -split '\|',2)[0]
    if ($shortId -cnotmatch '^[a-f0-9]{12}$') { throw 'MY_CLIENTS_DATABASE_RECEIPT_REJECTED' }
    $authReceiptPath = Join-Path $root 'database\auth\results\result.json'
    $clientReceiptPath = Join-Path $root 'database\client\results\result.json'
    foreach ($path in @($authReceiptPath,$clientReceiptPath)) { Assert-PrivatePath $path }
    $authReceipt = ConvertFrom-Json -AsHashtable -InputObject (Read-Scanned $authReceiptPath)
    $clientReceipt = ConvertFrom-Json -AsHashtable -InputObject (Read-Scanned $clientReceiptPath)
    $clusterId = [string]$clientReceipt.clusterId
    $installerSource = [string]$clientReceipt.sourceCommit
    if ($clusterId -cnotmatch '^[0-9]{1,20}$' -or $authReceipt.clusterId -cne $clusterId -or
        $installerSource -cnotmatch '^[a-f0-9]{40}$' -or $authReceipt.sourceCommit -cne $installerSource -or
        $authReceipt.initializationId -cne $proof -or $clientReceipt.initializationId -cne $proof -or
        $authReceipt.status -cne 'INITIALIZED' -or $clientReceipt.status -cne 'INITIALIZED' -or
        $authReceipt.service -cne 'auth' -or $clientReceipt.service -cne 'client' -or
        $authReceipt.database -cne $authDb -or $clientReceipt.database -cne $clientDb) {
        throw 'MY_CLIENTS_SETUP_RECEIPTS_REJECTED'
    }
    $null = Confirm-DatabaseTarget
    $settingsPath = Join-Path $root 'settings\client.json'
    $clientSettings = Read-PrivateJson $settingsPath
    if ($clientSettings.Contains('MyClientsSyntheticScope') -ne $AttestNonWorkerOwner.IsPresent) {
        throw 'MY_CLIENTS_RUNTIME_SCOPE_STATE_REJECTED'
    }
    $authCredential = Read-RoleCredential 'auth' 'Default' $authDb 'zeka_auth_runtime'
    $clientCredential = Read-RoleCredential 'client' 'ClientApiConnection' $clientDb 'zeka_client_runtime'
    $adminPath = Join-Path $root 'postgres-admin'
    Assert-PrivatePath $adminPath
    $adminValue = [IO.File]::ReadAllText($adminPath)
    try {
        if ($adminValue -cnotmatch '^[A-F0-9]{64}$') { throw 'MY_CLIENTS_ADMIN_IDENTITY_REJECTED' }
        $adminCredential = [PSCredential]::new('postgres',(ConvertTo-SecureString -String $adminValue -AsPlainText -Force))
    } finally { $adminValue = $null }

    $targetProbe = "SELECT json_build_object('admitted', true);"
    if (!(Invoke-FixtureSql $authDb 'zeka_auth_runtime' $authCredential $targetProbe -ReadOnly).admitted -or
        !(Invoke-FixtureSql $clientDb 'zeka_client_runtime' $clientCredential $targetProbe -ReadOnly).admitted) {
        throw 'MY_CLIENTS_DATABASE_BINDING_REJECTED'
    }

    $suffix = if ($EnrollmentAttempt -eq 1) { '' } else { "-attempt-$EnrollmentAttempt" }
    $directory = Join-Path (Join-Path $root ("enrollment" + $suffix)) $project
    if ($AttestNonWorkerOwner) {
        $stage = 'non-worker-owner-attestation'
        New-AttestedOwnerConfiguration $settingsPath $directory
        return
    }

    $stage = 'enrollment-empty-state'
    $authEmpty = @'
SELECT json_build_object('empty', NOT EXISTS (SELECT FROM public."AspNetUsers")
    AND NOT EXISTS (SELECT FROM public."Organisations")
    AND NOT EXISTS (SELECT FROM public."OrganisationMemberships"));
'@
    $clientEmpty = @'
SELECT json_build_object('empty', NOT EXISTS (SELECT FROM public."Clients")
    AND NOT EXISTS (SELECT FROM public."SocialWorkers")
    AND NOT EXISTS (SELECT FROM public."SocialCases"));
'@
    if (!(Invoke-FixtureSql $authDb 'postgres' $adminCredential $authEmpty -ReadOnly).empty -or
        !(Invoke-FixtureSql $clientDb 'postgres' $adminCredential $clientEmpty -ReadOnly).empty) {
        throw 'MY_CLIENTS_ENROLLMENT_DATA_ALREADY_PRESENT'
    }

    $stage = 'enrollment'
    Invoke-GenuineEnrollment $directory ("$project-enrollment" + $suffix)
    $bindings = Read-PrivateJson (Join-Path $directory 'synthetic-auth-bindings.json')
    if ($bindings.project -cne $project) { throw 'MY_CLIENTS_ENROLLMENT_PROJECT_REJECTED' }
    $orgA = Confirm-Guid $bindings.ownerA.organisationId
    $orgB = Confirm-Guid $bindings.ownerB.organisationId
    $ownerA = Confirm-Guid $bindings.ownerA.subjectId
    $ownerB = Confirm-Guid $bindings.ownerB.subjectId
    $assigned = Confirm-Guid $bindings.assigned.subjectId
    $other = Confirm-Guid $bindings.other.subjectId
    $memberA = Confirm-Guid $bindings.ownerA.membershipId
    $memberB = Confirm-Guid $bindings.ownerB.membershipId
    if (@($orgA,$orgB,$ownerA,$ownerB,$assigned,$other,$memberA,$memberB | Select-Object -Unique).Count -ne 8) {
        throw 'MY_CLIENTS_ENROLLMENT_IDENTITIES_NOT_DISTINCT'
    }
    'MY_CLIENTS_GENUINE_SYNTHETIC_IDENTITIES_READY'

    $stage = 'memberships'
    $membershipTemplate = Read-Scanned (Join-Path $PSScriptRoot 'seed-auth-memberships.sql')
    $memberships = @{}
    foreach ($person in @('assigned','other')) {
        $subject = if ($person -ceq 'assigned') { $assigned } else { $other }
        $sql = $membershipTemplate.Replace('__ORGANISATION__',$orgA).Replace('__OWNER__',$ownerA).
            Replace('__SUBJECT__',$subject).Replace('__ROLE_UPPER__',$person.ToUpperInvariant()).
            Replace('__FIXTURE_UPPER__',$FixtureId.ToUpperInvariant())
        $created = Invoke-FixtureSql $authDb 'zeka_auth_runtime' $authCredential $sql
        $memberships[$person] = Confirm-Guid $created.membershipId
    }

    $stage = 'assignment-fixture'
    $clientTemplate = Read-Scanned (Join-Path $PSScriptRoot 'seed-client-assignments.sql')
    $configuration = [ordered]@{
        Database=$clientDb; InitializationId=$proof; InitializationSource=$installerSource; Organisations=@()
    }
    $tenantA = $null
    foreach ($organisationId in @($orgA,$orgB)) {
        $alpha = $organisationId -ceq $orgA
        $primary = if ($alpha) { $memberships.assigned } else { $memberB }
        $secondary = if ($alpha) { $memberships.other } else { $memberB }
        $sql = $clientTemplate.Replace('__ORGANISATION__',$organisationId).Replace('__PRIMARY__',$primary).
            Replace('__SECONDARY__',$secondary).Replace('__IS_ALPHA__',$alpha.ToString().ToLowerInvariant()).
            Replace('__MARKER__',$marker)
        $sql += [char]10
        $sql += Read-CohortSql $organisationId $memberA
        $seeded = Invoke-FixtureSql $clientDb 'zeka_client_runtime' $clientCredential $sql
        if ($seeded.fingerprint -cnotmatch '^[a-f0-9]{64}$' -or
            ($alpha -and ($seeded.clients -ne 6 -or $seeded.workers -ne 2 -or $seeded.cases -ne 8)) -or
            (!$alpha -and ($seeded.clients -ne 1 -or $seeded.workers -ne 1 -or $seeded.cases -ne 1))) {
            throw 'MY_CLIENTS_ASSIGNMENT_IDENTITY_REJECTED'
        }
        $configuration.Organisations += [ordered]@{OrganisationId=$organisationId; Fingerprint=$seeded.fingerprint}
        if ($alpha) { $tenantA = $seeded }
    }

    $stage = 'seal'
    $seal = (Read-Scanned (Join-Path $PSScriptRoot 'seal-client-cohort.sql')).
        Replace('__ORG_A__',$orgA).Replace('__ORG_B__',$orgB).Replace('__MARKER__',$marker)
    $sealed = Invoke-FixtureSql $clientDb 'postgres' $adminCredential $seal -ReadOnly
    if (!$sealed.admitted) { throw 'MY_CLIENTS_DATABASE_SEAL_REJECTED' }
    $clientSettings.MyClientsSyntheticScope = $configuration
    $pendingSettings = Join-Path $root 'settings\client.my-clients-pending'
    Write-NewPrivateFile $pendingSettings ($clientSettings | ConvertTo-Json -Depth 16)
    Assert-PrivatePath $settingsPath
    [IO.File]::Move($pendingSettings,$settingsPath,$true)
    Assert-PrivatePath $settingsPath

    $report = [ordered]@{
        project=$project
        clients=7; workers=3; cases=9
        appOrigin="https://app.$($zone):24447"
        apiOrigin="https://app.$($zone):24447"
        organisation=[ordered]@{id=$orgA; name=$bindings.ownerA.name}
        rows=@($tenantA.expectedVisible)
        contactTarget=[ordered]@{
            id=$tenantA.contactTargetId; visibleText='Fixture row 42, 1000 Example'; optionalMissing='Non renseigné'
        }
    }
    Write-NewPrivateFile $publicReceiptPath ($report | ConvertTo-Json -Depth 12)
    'MY_CLIENTS_SYNTHETIC_COHORT_SEALED'
} catch {
    $safe = if ($_.Exception.Message -match '^MY_CLIENTS_[A-Z_]+(?: \(native [0-9]+(?:, SQLSTATE [A-Z0-9,]*)?\))?$') {
        $_.Exception.Message
    } else { 'MY_CLIENTS_UNEXPECTED_FIXTURE_FAILURE' }
    Write-Error "$stage $safe" -ErrorAction Continue
    exit 1
} finally {
    foreach ($credential in @($authCredential,$clientCredential,$adminCredential)) {
        if ($null -ne $credential) { $credential.Password.Dispose() }
    }
    $authCredential = $clientCredential = $adminCredential = $clientSettings = $null
}
