[SetUpFixture]
public class TestEnvironmentSetup
{
    [OneTimeSetUp]
    public void SetTestEnvironment()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
    }
}
