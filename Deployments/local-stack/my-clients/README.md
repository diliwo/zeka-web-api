# My Clients local fixture

This Windows fixture supports the CM-US-01 read-only journey on dedicated synthetic data. PostgreSQL 17, RabbitMQ, Mailpit, the HTTPS APIs and the frontend all have task-owned resources. The prior beneficiary lookup fixture and owner-managed Mailpit stay outside this project.

## Prepare the fixture

Run from the backend task worktree using PowerShell 7.4 or later on the admitted Windows Rancher Desktop engine. Use a fresh eight-character lowercase hexadecimal fixture ID. The script checks that the fixture's address ranges do not overlap the current Windows, Rancher or Docker routes.

    $fixture = '<fresh eight-character lowercase hexadecimal ID>'
    $dir = 'Deployments/local-stack/my-clients'
    pwsh -NoProfile -File "$dir/New-MyClientsFixture.ps1" -FixtureId $fixture -Stage Infrastructure
    pwsh -NoProfile -File "$dir/New-MyClientsFixture.ps1" -FixtureId $fixture -Stage Tls

Build the existing database setup runner in Release from the reviewed source using locked restore and pass its actual commit through the build's ZekaSourceSha property. Use the existing setup Dockerfile with only the Release publish output under published/. Apply OCI revision and com.diliwo.zeka.my-clients labels for the exact source and fixture ID.

Initialize only this project's fresh PostgreSQL cluster. The runner uses the existing Auth and Client bootstrap SQL, database names, roles, migration artifacts and permission verification. A clean separate checkout of the exact installer revision can be supplied when the task branch has advanced.

    pwsh -NoProfile -File "$dir/New-MyClientsFixture.ps1" -FixtureId $fixture -Stage Configure -SetupImage $imageId -SetupSource $sourceSha -SetupRepository $installerCheckout

Build the Auth, Gateway and Client Release outputs in separate build contexts containing the app/ publish output and the fixture's public ca.pem copied as my-clients-ca.crt. Use Api.Dockerfile and tag each result zeka-my-clients-<service>-exact:<fixture ID>. Build the Angular production static files separately using Frontend.Dockerfile. Its context contains html/, my-clients-nginx.conf and my-clients-upstream.conf. Replace the literal FIXTURE_DNS_ZONE in the copied nginx files with <fixture ID>.my-clients.zeka-m1.test. Use an empty html/assets/config/config.json placeholder for the runtime bind. Tag the image zeka-my-clients-frontend:<fixture ID>. Use the same fixture and exact source labels on all images. Keep private keys, credentials and generated runtime settings outside every build context.

## Enroll, seed and run

    pwsh -NoProfile -File "$dir/Start-MyClientsApplications.ps1" -FixtureId $fixture -Enrollment
    pwsh -NoProfile -File "$dir/Seed-MyClientsData.ps1" -FixtureId $fixture
    pwsh -NoProfile -File "$dir/Seed-MyClientsData.ps1" -FixtureId $fixture -AttestNonWorkerOwner
    $clientImage = docker --context default image inspect "zeka-my-clients-client-exact:${fixture}" --format '{{.ID}}'
    if ($LASTEXITCODE -ne 0) { throw 'The exact fixture Client image is missing.' }
    pwsh -NoProfile -File "$dir/Start-MyClientsApplications.ps1" -FixtureId $fixture -UseAttestedOwnerConfiguration -ExpectedClientImage $clientImage

Enrollment uses the genuine HTTPS Gateway, Auth registration, isolated Mailpit, deliberate email verification and genuine sessions. The fixture seeds both organisations and UTC wall values for half-open assignment intervals. The seeder verifies the same PostgreSQL 17 cluster, owned data volume and database identities recorded by the installer before enrollment or seeding. It verifies catalogue counts and per-organisation fingerprints before supplying the protected synthetic scope to Client. The installer database identity stays intact.

The read-only owner attestation verifies the fictional owner's active Auth membership and absence from the sealed Client staff projection. It saves separate protected settings for the verified empty owner workload. Use the same enrollment attempt for seeding and attestation if a guarded recovery uses a non-default attempt. When replacing the Client in a running fixture, also pass its current immutable image ID as `-PreviousClientImage` and the verified replacement ID as `-ExpectedClientImage` to switch only that service.

Open the exact origin https://app.<fixture ID>.my-clients.zeka-m1.test:24447 from a disposable Chromium profile on the fixture's edge network with only the fixture CA added to that profile's trust. Windows ingress binds to IPv4 loopback. Keep hostname and certificate validation enabled. Existing Windows hosts entries and trust stores need no changes.

The protected runtime directory under D:\Workspace\ZekaLocal\zeka-my-clients-<fixture ID> holds the public CA and the synthetic-cohort.json witness inputs. Genuine synthetic credentials stay in the nested enrollment directory. Use the assigned role to observe its two Alpha rows, deliberately expand a contact and open the guarded dossier. The organisation's ViewAll owner has zero rows of their own. Keep the runtime, all credentials and raw test data out of Git and test output.
