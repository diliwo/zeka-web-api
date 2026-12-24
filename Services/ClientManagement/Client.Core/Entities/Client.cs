using System.Text.RegularExpressions;
using ClientManagement.Core.Common;
using ClientManagement.Core.Enums;
using ClientManagement.Core.Exceptions;
using ClientManagement.Core.ValueObjects;

namespace ClientManagement.Core.Entities
{
    public partial class Client : AggregateRoot
    {
        public string? ReferenceNumber { get; set; }
        public CivilStatus? CivilStatus { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string FullName => $"{LastName} {FirstName}";
        public Gender? Gender { get; set; }
        public string? GenderIdentity { get; private set; }
        public string? Pronouns { get; private set; }
        public DateTime? BirthDate { get; set; }
        public string? PlaceOfBirth { get; set; }
        public string? Nationality { get; set; }
        private Niss? _niss;
        public string? Ssn
        {
            get => _niss?.Value;
            set
            {
                if (value is not null || _niss is not null)
                    _niss = Niss.Parse(value);
            }
        }
        public Email? Email { get; set; }
        public Phone? Phone { get; set; }
        public Phone? MobilePhone { get; set; }
        public ValueObjects.Language? NativeLanguage { get; set; }
        public ValueObjects.Language? ContactLanguage { get; set; }
        public Address? Address { get; set; }
        public string? SocialWorkerName { get; set; }
        public string? AddressBox { get; private set; }
        public string[]? EmailAddresses { get; private set; }
        public string[]? PhoneNumbers { get; private set; }
        public Guid? CreatorMembershipId { get; private set; }
        public Guid? CreatorSubjectId { get; private set; }
        public DateTime? CreatedAtUtc { get; private set; }
        public virtual IList<SocialCase> SocialCases { get; set; } = new List<SocialCase>();
        public virtual IList<SchoolRegistration> SchoolRegistrations { get; set; } = new List<SchoolRegistration>();
        public virtual IList<ProfessionnalExperience> ProfessionnalExpectations { get; set; } = new List<ProfessionnalExperience>();
        public virtual IList<MonitoringReport> MonitoringReports { get; set; } = new List<MonitoringReport>();
        public IEnumerable<SchoolRegistration> Registrations
        {
            get => SchoolRegistrations;
        }

        // Existing SSNs are parsed on materialization. A missing historical identifier is supported.
        private Client()
        {
        }

        public Client(
            string referenceNumber,
            CivilStatus civilStatus,
            string firstFirstName,
            string lastName,
            Gender gender,
            DateTime birthDate,
            string placeOfBirth,
            string nationality,
            string ssn,
            Email email,
            Phone phone,
            Phone mobilePhone,
            ValueObjects.Language nativeLanguage,
            ValueObjects.Language contactLanguage,
            Address address,
            string socialWorkerName) {

            if (string.IsNullOrEmpty(firstFirstName))
            {
                throw new ArgumentNullException(nameof(firstFirstName));
            }

            if (string.IsNullOrEmpty(lastName))
            {
                throw new ArgumentNullException(nameof(lastName));
            }



            ReferenceNumber = referenceNumber;
            CivilStatus = civilStatus;
            FirstName = firstFirstName;
            LastName = lastName;
            Gender = gender;
            BirthDate = birthDate;
            PlaceOfBirth = placeOfBirth;
            Nationality = nationality;
            _niss = Niss.Parse(ssn);
            Email = email;
            Phone = phone;
            MobilePhone = mobilePhone;
            NativeLanguage = nativeLanguage;
            ContactLanguage = contactLanguage;
            Address = address;
            SocialWorkerName = socialWorkerName;
        }

        public static Client CreateSelfAssigned(string firstName, string lastName, DateOnly? dateOfBirth,
            string? gender, string? pronouns, string? addressBox, IReadOnlyList<string> emails,
            IReadOnlyList<string> phoneNumbers, Guid membershipId, Guid subjectId, DateTime createdAtUtc)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(firstName);
            ArgumentException.ThrowIfNullOrWhiteSpace(lastName);
            if (membershipId == Guid.Empty || subjectId == Guid.Empty || createdAtUtc.Kind != DateTimeKind.Utc
                || createdAtUtc.Ticks % 10 != 0)
                throw new ArgumentException("Invalid beneficiary creation attribution.");

            return new Client
            {
                FirstName = firstName,
                LastName = lastName,
                BirthDate = dateOfBirth?.ToDateTime(TimeOnly.MinValue),
                GenderIdentity = gender,
                Pronouns = pronouns,
                AddressBox = addressBox,
                EmailAddresses = emails.ToArray(),
                PhoneNumbers = phoneNumbers.ToArray(),
                CreatorMembershipId = membershipId,
                CreatorSubjectId = subjectId,
                CreatedAtUtc = createdAtUtc
            };
        }

        public void UpdateNativeLanguage(string nativeLanguage)
        {
            string nativeLanguagePattern = @"^[a-zA-Z àâäèéêëîïôœùûüÿçÀÂÄÈÉÊËÎÏÔŒÙÛÜŸÇ]{4,}$";
            if (!string.IsNullOrWhiteSpace(nativeLanguage) && !Regex.Match(nativeLanguage, nativeLanguagePattern, RegexOptions.IgnoreCase).Success)
            {
                throw new InvalidLanguageNameFormatException(nativeLanguage);
            }

            NativeLanguage = string.IsNullOrWhiteSpace(nativeLanguage) ? null : new ValueObjects.Language(nativeLanguage);
        }
    }
}
