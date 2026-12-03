using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdminAreaManagement.Application.Common.Authorization;
using AdminAreaManagement.Application.Staffs;

namespace AdminAreaManagement.Infrastructure.Authorization;

public sealed class StaffMembershipClient(HttpClient client, ITenantAccessCredential credential) : IStaffMembershipLink
{
    public async Task<CaseWorkerProfile?> ReadActivationProfileAsync(Guid organisationId, Guid membershipId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credential.BearerToken))
            throw new TenantAccessException(AccessFailure.Unauthenticated);
        if (organisationId == Guid.Empty || membershipId == Guid.Empty) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/v1/tenant-access/{organisationId:D}/memberships/{membershipId:D}/case-worker-profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.BearerToken);
        try
        {
            using var response = await client.SendAsync(request, deadline.Token);
            if (response.StatusCode == HttpStatusCode.Forbidden) return null;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new TenantAccessException(AccessFailure.Unauthenticated);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new TenantAccessException(AccessFailure.Unavailable);

            var profile = await response.Content.ReadFromJsonAsync<CaseWorkerProfile>(cancellationToken: deadline.Token);
            if (profile is null || profile.MembershipId != membershipId
                || !Valid(profile.FirstName, 100) || !Valid(profile.LastName, 100) || !Valid(profile.UserName, 256))
                throw new TenantAccessException(AccessFailure.Unavailable);
            return profile;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TenantAccessException(AccessFailure.Unavailable); }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        { throw new TenantAccessException(AccessFailure.Unavailable); }

        static bool Valid(string? value, int length) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= length && !value.Contains('\0');
    }

    public async Task<bool> IsActiveAsync(Guid organisationId, Guid membershipId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credential.BearerToken)) throw new TenantAccessException(AccessFailure.Unauthenticated);
        if (organisationId == Guid.Empty || membershipId == Guid.Empty) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/v1/tenant-access/{organisationId:D}/memberships/{membershipId:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.BearerToken);
        try
        {
            using var response = await client.SendAsync(request, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) return true;
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new TenantAccessException(AccessFailure.Unauthenticated);
            if (response.StatusCode == HttpStatusCode.Forbidden) return false;
            throw new TenantAccessException(AccessFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TenantAccessException(AccessFailure.Unavailable); }
        catch (HttpRequestException) { throw new TenantAccessException(AccessFailure.Unavailable); }
    }
}
