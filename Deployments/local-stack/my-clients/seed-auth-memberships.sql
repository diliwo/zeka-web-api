DO $fixture$
BEGIN
    PERFORM set_config('zeka.organisation_id', '__ORGANISATION__', true);
    IF zeka.current_organisation_id() IS DISTINCT FROM '__ORGANISATION__'::uuid
       OR NOT EXISTS (SELECT FROM public."AspNetUsers" WHERE "Id" = '__SUBJECT__'::uuid
           AND "EmailConfirmed" AND "Status" = 2
           AND "NormalizedEmail" ~ '^MY-CLIENTS-__FIXTURE_UPPER__-__ROLE_UPPER__-[0-9A-F]{12}@EXAMPLE\.INVALID$')
       OR NOT EXISTS (SELECT FROM public."Organisations" WHERE "Id" = '__ORGANISATION__'::uuid
           AND "OwnerUserId" = '__OWNER__'::uuid AND "Status" = 2)
       OR NOT EXISTS (SELECT FROM public."PermissionSets"
           WHERE "Id" = 'd8eceeeb-b796-4d77-92a5-6a11fab10a04'::uuid AND "Code" = 'LimitedViewer' AND "IsSystem")
       OR EXISTS (SELECT FROM public."OrganisationMemberships" WHERE "UserId" = '__SUBJECT__'::uuid)
    THEN
        RAISE SQLSTATE 'P5302' USING MESSAGE = 'Synthetic Auth subject binding rejected';
    END IF;
END
$fixture$;
INSERT INTO public."OrganisationMemberships"
    ("Id","OrganisationId","UserId","PermissionSetId","Status","JoinedAtUtc","ConcurrencyVersion")
VALUES (gen_random_uuid(), '__ORGANISATION__'::uuid, '__SUBJECT__'::uuid,
    'd8eceeeb-b796-4d77-92a5-6a11fab10a04'::uuid, 1, statement_timestamp(), 1)
RETURNING json_build_object('membershipId',"Id");
