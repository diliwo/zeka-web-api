using System.Linq.Dynamic.Core;
using AdminAreaManagement.Core.Entities;
using AdminAreaManagement.Core.Interfaces;
using LinqKit;
using Microsoft.EntityFrameworkCore;

namespace AdminAreaManagement.Infrastructure.Persistence
{
    public class StaffMemberRepository : IStaffMemberRepository
    {
        private readonly ApplicationDbContext _context;

        public StaffMemberRepository() { }

        public StaffMemberRepository(ApplicationDbContext context)
        {
            _context = context;
        }

        public void Persist(StaffMember referent)
        {
            if (referent.Id == default(int))
            {
                _context.StaffMembers.Add(referent);
            }
            else
            {
                _context.StaffMembers.Update(referent);
            }
        }

        public StaffMember Get(int id)
        {
            return _context.StaffMembers.FirstOrDefault(s => s.Id == id);
        }

        public Task<StaffMember?> FindByMembershipAsync(Guid organisationId, Guid membershipId,
            CancellationToken cancellationToken) =>
            _context.StaffMembers.SingleOrDefaultAsync(staff => staff.OrganisationId == organisationId
                && staff.OrganisationMembershipId == membershipId, cancellationToken);

        public bool StaffMemberBelongsToTeam(string username, int idService)
        {
            bool result = false;
            var referent = _context.StaffMembers.FirstOrDefault(s => s.UserName == username && s.TeamId == idService && s.Softdelete != true);

            if (referent != null)
            {
                result = true;
            }

            return result;
        }

        public IQueryable<StaffMember> GetStaffMembers(string filter = null, string orderBy = "")
        {
            var referents = _context.StaffMembers.AsNoTracking().AsExpandable().Where(p => p.Softdelete != true);

            if (!string.IsNullOrEmpty(filter))
            {
                var predicate = PredicateBuilder.New<StaffMember>();

                predicate = predicate.Or(p => p.LastName.ToLower().Contains(filter.ToLower().Trim()));
                predicate = predicate.Or(p => p.FirstName.ToLower().Contains(filter.ToLower().Trim()));
                predicate = predicate.Or(p => p.Team.Name.ToLower().Contains(filter.ToLower().Trim()));

                referents = referents.Where(predicate);
            }

            return referents;
        }

        public void SoftDelete(StaffMember Referent)
        {
            _context.StaffMembers.Update(Referent);
        }

        public void Dispose()
        {
            if (_context !=null)
            {
                _context.Dispose();
            }
        }
    }
}
