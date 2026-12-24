using ClientManagement.Core.Common;

namespace ClientManagement.Core.Entities
{
    public class SocialCase : TenantOwnedEntity
    {
        public DateTime StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public DateTime? StartedAtUtc { get; private set; }

        public static SocialCase StartSelfAssignment(Client client, int workerId, DateTime startedAtUtc)
        {
            if (client.CreatedAtUtc != startedAtUtc || workerId <= 0 || startedAtUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Invalid initial assignment attribution.");

            return new SocialCase
            {
                Client = client,
                SocialWorkerId = workerId,
                StartDate = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Unspecified),
                StartedAtUtc = startedAtUtc
            };
        }
        public int SocialWorkerId { get; set; }
        public SocialWorker SocialWorker { get; set; }
        public int ClientId { get; set; }
        public Client Client { get; set; }
        public String? Note { get; set; }
        public string? ReasonOfClosure { get; set; }

        public bool IsActif => CurrentAssignment.ActiveAt(DateTime.UtcNow, DateTime.Today).Compile()(this);

        public SocialCase()
        {
        }

        public SocialCase(Client client,  DateTime startDate, SocialWorker socialWorker, String? note = "")
        {
            Client = client;
            StartDate = startDate;
            SocialWorker = socialWorker;
            Note = note;
        }
    }
}
