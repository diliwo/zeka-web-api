DO $fixture$
BEGIN
    IF (SELECT count(*) FROM public."Clients") <> 7
       OR (SELECT count(*) FROM public."SocialWorkers") <> 3
       OR (SELECT count(*) FROM public."SocialCases") <> 9
       OR EXISTS (SELECT FROM public."Clients" WHERE "OrganisationId" NOT IN ('__ORG_A__'::uuid,'__ORG_B__'::uuid)
           OR "CreatedBy" <> '__MARKER__')
       OR EXISTS (SELECT FROM public."SocialWorkers" WHERE "OrganisationId" NOT IN ('__ORG_A__'::uuid,'__ORG_B__'::uuid)
           OR "CreatedBy" <> '__MARKER__')
       OR EXISTS (SELECT FROM public."SocialCases" WHERE "OrganisationId" NOT IN ('__ORG_A__'::uuid,'__ORG_B__'::uuid)
           OR "CreatedBy" <> '__MARKER__')
    THEN
        RAISE SQLSTATE 'P5304' USING MESSAGE = 'Fresh synthetic database scope rejected';
    END IF;
END
$fixture$;
SELECT json_build_object('admitted', true);
