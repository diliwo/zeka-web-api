DO $fixture$
BEGIN
    PERFORM set_config('zeka.organisation_id', '__ORGANISATION__', true);
    IF zeka.current_organisation_id() IS DISTINCT FROM '__ORGANISATION__'::uuid
       OR (SELECT count(*) FROM pg_catalog.pg_class
           WHERE oid IN ('public."Clients"'::regclass, 'public."SocialWorkers"'::regclass, 'public."SocialCases"'::regclass)
             AND relrowsecurity AND relforcerowsecurity
             AND relowner <> (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)) <> 3
    THEN
        RAISE SQLSTATE 'P5305' USING MESSAGE = 'Synthetic cohort read binding rejected';
    END IF;
END
$fixture$;

-- Canonical minimal identity/interval lines, lowercase GUIDs, ASCII decimal and LF.
WITH exact_rows(kind, id, line) AS (
    SELECT 1, "Id", 'client:' || "Id" || ':' || ("Softdelete"::int) FROM public."Clients"
    UNION ALL
    SELECT 2, "SocialWorkerId", 'worker:' || "SocialWorkerId" || ':' || "OrganisationMembershipId"
        || ':' || "ProjectionVersion" || ':' || "LastProjectionEventId" || ':' || ("Softdelete"::int)
    FROM public."SocialWorkers"
    UNION ALL
    SELECT 3, "SchoolRegistrationId", 'case:' || "SchoolRegistrationId" || ':' || "ClientId"
        || ':' || "SocialWorkerId" || ':' || to_char("StartDate",'YYYY-MM-DD"T"HH24:MI:SS.US')
        || ':' || coalesce(to_char("EndDate",'YYYY-MM-DD"T"HH24:MI:SS.US'), '-') || ':' || ("Softdelete"::int)
    FROM public."SocialCases"
)
SELECT json_build_object(
    'fingerprint', encode(sha256(convert_to(string_agg(line, chr(10) ORDER BY kind,id) || chr(10), 'UTF8')), 'hex'),
    'clients', (SELECT count(*) FROM public."Clients"),
    'workers', (SELECT count(*) FROM public."SocialWorkers"),
    'cases', (SELECT count(*) FROM public."SocialCases"),
    'ownerHasNoStaffProjection', NOT EXISTS (SELECT FROM public."SocialWorkers"
        WHERE "OrganisationMembershipId" = '__OWNER_MEMBERSHIP__'::uuid),
    'expectedVisible', (SELECT json_agg(json_build_object('beneficiaryId',"Id", 'firstName',"FirstName",
        'lastName',"LastName", 'dateOfBirth',"BirthDate") ORDER BY "LastName","FirstName","Id")
        FROM public."Clients" WHERE "ReferenceNumber" IN ('__MARKER__-current','__MARKER__-handover')),
    'contactTargetId', (SELECT "Id" FROM public."Clients" WHERE "ReferenceNumber" = '__MARKER__-current'))
FROM exact_rows;
