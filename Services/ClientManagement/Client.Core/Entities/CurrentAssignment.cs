using System.Linq.Expressions;

namespace ClientManagement.Core.Entities;

public static class CurrentAssignment
{
    // Calendar dates: start inclusive, end exclusive. A future end does not end today's assignment.
    public static Expression<Func<SocialCase, bool>> ActiveOn(DateTime date) =>
        support => !support.Softdelete && support.StartDate <= date
            && (support.EndDate == null || support.EndDate > date);

    public static Expression<Func<SocialCase, bool>> ActiveAt(DateTime instantUtc, DateTime legacyBoundary) =>
        support => !support.Softdelete && (support.StartedAtUtc.HasValue
            ? support.StartedAtUtc <= instantUtc && support.EndDate == null
            : support.StartDate <= legacyBoundary && (support.EndDate == null || support.EndDate > legacyBoundary));
}
