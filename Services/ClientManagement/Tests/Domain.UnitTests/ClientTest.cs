using ClientManagement.Core.Entities;
using ClientManagement.Core.Exceptions;
using ClientManagement.Tests.Common;
using Xunit.Abstractions;

namespace Domain.UnitTests
{
    public class ClientTest
    {
        private readonly Client clientTest;
        private readonly ITestOutputHelper _output; //for custom test output message

        public ClientTest(ITestOutputHelper output)
        {
            clientTest = SyntheticClient.Create(SyntheticClient.Niss());
            _output = output;
        }
        [Fact]
        public void Contructor_FirstnameNull_ThrowException()
        {
            Action action = () =>
                SyntheticClient.Create(SyntheticClient.Niss(), string.Empty, "Client");
            Assert.Throws<ArgumentNullException>(action);
        }

        [Fact]
        public void Contructor_LastNameNull_ThrowException()
        {
            Action action = () =>
                SyntheticClient.Create(SyntheticClient.Niss(), "Synthetic", string.Empty);
            Assert.Throws<ArgumentNullException>(action);
        }

        [Fact]
        public void Contructor_FormatNiss_ThrowException()
        {
            Action action = () =>
                SyntheticClient.Create("invalid-test-niss");
            Assert.Throws<InvalidNissFormatException>(action);
        }

        [Fact]
        public void HaveFullNameStartingWithLastName()
        {
            Assert.StartsWith("Client", clientTest.FullName, StringComparison.CurrentCultureIgnoreCase);
        }


        [Fact]
        public void HaveFullNameEndingWithFirstName()
        {
            Assert.EndsWith("Synthetic", clientTest.FullName, StringComparison.CurrentCultureIgnoreCase);
        }

        [Fact]
        public void ListOfCaseshouldNotBeNull()
        {
            Assert.NotNull(clientTest.SocialCases);
        }

        [Fact]
        public void ListOfSchoolRegistrationsShouldNotBeNull()
        {
            _output.WriteLine("Test if null");
            Assert.NotNull(clientTest.SchoolRegistrations);
        }


    }
}
