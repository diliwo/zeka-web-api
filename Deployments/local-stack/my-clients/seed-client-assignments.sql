DO $fixture$
BEGIN
    PERFORM set_config('zeka.organisation_id', '__ORGANISATION__', true);
    IF zeka.current_organisation_id() IS DISTINCT FROM '__ORGANISATION__'::uuid
       OR EXISTS (SELECT FROM public."Clients")
       OR EXISTS (SELECT FROM public."SocialWorkers")
       OR EXISTS (SELECT FROM public."SocialCases")
       OR (SELECT count(*) FROM pg_class WHERE oid IN
           ('public."Clients"'::regclass, 'public."SocialWorkers"'::regclass, 'public."SocialCases"'::regclass)
           AND relrowsecurity AND relforcerowsecurity AND relowner <> (SELECT oid FROM pg_roles WHERE rolname = current_user)) <> 3
    THEN
        RAISE SQLSTATE 'P5303' USING MESSAGE = 'Synthetic Client catalogue binding rejected';
    END IF;
END
$fixture$;

-- All interval endpoints below are deliberately seeded as UTC wall values in
-- PostgreSQL timestamp without time zone columns. No legacy write path is used.
WITH fixture(reference, first_name, last_name, birthday, contact) AS (VALUES
    ('current', 'Fictional', 'Able', date '2000-01-02', true),
    ('handover', 'Fictional', 'Baker', date '2001-02-03', false),
    ('overlap', 'Fictional', 'Conflict', date '1997-11-12', false),
    ('ended', 'Fictional', 'Ended', date '1996-09-10', false),
    ('future', 'Fictional', 'Future', date '1995-07-08', false),
    ('other', 'Fictional', 'Other', date '1994-04-05', false)
)
INSERT INTO public."Clients"
    ("ReferenceNumber","CivilStatus","FirstName","LastName","Gender","BirthDate","PlaceOfBirth",
     "Nationality","Ssn","SocialWorkerName","CreatedBy","Created","LastModifiedBy","Softdelete","OrganisationId",
     "Email_EmailAddress","Address_Street","Address_Number","Address_PostalCode","Address_City")
SELECT '__MARKER__-' || reference, 4, first_name, last_name, 0, birthday, 'Fictional location',
    'Fictional nationality', 'INVALID-' || reference, 'Unused synthetic display label', '__MARKER__',
    statement_timestamp() AT TIME ZONE 'UTC', '__MARKER__', false, '__ORGANISATION__'::uuid,
    CASE WHEN contact THEN 'contact@example.invalid' END, CASE WHEN contact THEN 'Fixture row' END,
    CASE WHEN contact THEN '42' END, CASE WHEN contact THEN '1000' END, CASE WHEN contact THEN 'Example' END
FROM fixture
WHERE __IS_ALPHA__ OR reference = 'current';

WITH staff(role, membership) AS (VALUES ('primary','__PRIMARY__'::uuid), ('secondary','__SECONDARY__'::uuid))
INSERT INTO public."SocialWorkers"
    ("FirstName","LastName","UserName","TeamName","TeamAcronym","CreatedBy","Created","LastModifiedBy",
     "Softdelete","OrganisationId","LastProjectionEventId","OrganisationMembershipId","ProjectionVersion")
SELECT 'Fictional', role, '__MARKER__-' || role, 'Synthetic fixture', 'FIXTURE', '__MARKER__',
    statement_timestamp() AT TIME ZONE 'UTC', '__MARKER__', false, '__ORGANISATION__'::uuid, gen_random_uuid(), membership, 1
FROM staff
WHERE __IS_ALPHA__ OR role = 'primary';

WITH intervals(reference, worker, started, ended) AS (VALUES
    ('current', 'primary', interval '-20 minutes', NULL::interval),
    ('handover', 'secondary', interval '-30 minutes', interval '-10 minutes'),
    ('handover', 'primary', interval '-10 minutes', NULL),
    ('overlap', 'primary', interval '-30 minutes', NULL),
    ('overlap', 'secondary', interval '-20 minutes', NULL),
    ('ended', 'primary', interval '-20 minutes', interval '-5 minutes'),
    ('future', 'primary', interval '3 hours', NULL),
    ('other', 'secondary', interval '-20 minutes', NULL)
), anchor AS (SELECT date_trunc('second', statement_timestamp() AT TIME ZONE 'UTC') AS instant)
INSERT INTO public."SocialCases"
    ("StartDate","EndDate","SocialWorkerId","ClientId","CreatedBy","Created","LastModifiedBy","Softdelete","OrganisationId")
SELECT anchor.instant + periods.started, anchor.instant + periods.ended, w."SocialWorkerId", c."Id",
    '__MARKER__', anchor.instant, '__MARKER__', false, '__ORGANISATION__'::uuid
FROM intervals periods CROSS JOIN anchor
JOIN public."Clients" c ON c."ReferenceNumber" = '__MARKER__-' || periods.reference
JOIN public."SocialWorkers" w ON w."UserName" = '__MARKER__-' || periods.worker;
