# Local beneficiary creation

Use a fresh Windows Docker project for fictional data. Keep the existing My Clients fixture and its sealed cohort available for regression checks.

## Provision the fixture

1. Build the Windows-verified API and Angular sources from the reviewed task revisions. Build the existing `Tools/Zeka.LocalStack.DatabaseSetup/Dockerfile` from the exact API revision using the locked package feed.
2. Follow the isolated infrastructure and HTTPS provisioning pattern in [beneficiary lookup](../beneficiary-lookup/README.md). Give the new project the name `zeka-beneficiary-creation-<fixture id>`, label its internal network `com.diliwo.zeka.beneficiary-creation=<fixture id>`, and choose unused loopback and network addresses. Keep PostgreSQL, RabbitMQ, Mailpit and the application downstreams private. Only the Gateway browser ingress needs a host port.
3. Initialize the fresh PostgreSQL 17 cluster for Auth, AdminArea and Client through the existing guarded installer. Keep its three source-bound receipts under the private fixture root at `database/<service>/results/result.json`. Use the usual restricted runtime role of each service. Record the new internal network under `infrastructure.json` in the same format as the existing fixture tooling.
4. Sign in with an enrolled fictional Owner/Admin and create the fictional organisation. Add a second fictional organisation and independent accounts for the denial checks. Configure the existing AdminArea publisher and Client projection subscriber with the fixture's isolated broker and their own protected worker credentials. Configure the Gateway's exact AdminArea HTTPS downstream using the fixture CA and SAN.
5. Before starting Client, run the settings stage with the verified installer source and the actual fictional organisation IDs.

   ```powershell
   $organisations = @('<organisation-a>', '<organisation-b>')
   & .\Deployments\local-stack\beneficiary-creation\New-BeneficiaryCreationSettings.ps1 `
     -FixtureId '<fixture-id>' -SetupSource '<api-commit>' -OrganisationIds $organisations
   ```

6. Mount the generated private `client.beneficiary-creation.json` read-only as Client's existing `/app/appsettings.LocalStack.json`. Verify HTTPS readiness and the live Gateway/Auth/Client downstream identities. Keep the receipt HMAC key in that file. Retain the prior key versions referenced by the fixture when replacing the active key.

## Exercise the journey

- As Owner/Admin, activate an existing member from Case workers. Check that the member stays pending until the versioned Client worker projection arrives.
- Sign in as the activated member, select the organisation, and open Create Beneficiary. Check the displayed assignee, enter fictional details, and submit. Check one committed beneficiary, one linked initial case, one receipt and the matching immutable creator.
- Reload My Clients, open the dossier and Case tracker, and verify one entry and the canonical UTC instant. If supplied, Box/Bus, voluntary identity fields and distinct contact values should round-trip.
- Check another tenant, a member without create or read permission, an inactive projection, wrong Origin or CSRF, a forged assignee, and conflicting same-key retry. Keep results from the provider fixture and the live browser separate. Before releasing a real fixture, check the exact applicable migrations, manifests and CI results.

The settings stage requires an empty, separately provisioned Client cohort. It refuses an existing Client container or a legacy seal. The application rejects a mixed/unknown cohort and checks the protected runtime, new schema and beneficiary provenance without resealing historical data.
