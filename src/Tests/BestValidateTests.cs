using System.Diagnostics;

namespace Windlet.Tests;

/// <summary>
/// The gate's last step (scripts/gate.sh, gate.ps1): best-validate, BEST's own validator, on the manifest and the tenant surface
/// of the real pipeline served on a port, over the fake of Windlet.Accounting, so it needs no broker and no Elasticsearch, in CI
/// as on a laptop. Explicit: it runs npx, so only the gate selects it (<c>--filter TestCategory=BestValidate</c>).
/// </summary>
[TestFixture, Explicit("runs best-validate through npx: the gate selects it"), Category("BestValidate")]
public class BestValidateTests
{
    [Test]
    public async Task The_manifest_and_the_tenant_surface_pass_best_validate()
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("WINDLET_GATE_PORT"), out var p) ? p : 5181;
        var url = $"http://localhost:{port}";
        using var factory = new WindletServerFactory();
        factory.UseKestrel(port);
        factory.StartServer();

        // A throwaway account and its key, minted the way the person does, so the validator probes the tenant surface as an agent would.
        var account = Guid.NewGuid().ToString();
        var key = await Testbed.KeyFor(factory, account, label: "gate");

        var arguments = $"--yes @behavioralstate/best-validate {url} --tenant {account} --api-key {key} --probe-registration";
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", $"/c npx {arguments}")
            : new ProcessStartInfo("npx", arguments);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var validator = Process.Start(start)!;
        var output = validator.StandardOutput.ReadToEndAsync();
        var errors = validator.StandardError.ReadToEndAsync();
        await validator.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token);
        var said = (await output).Replace(key, "<key>") + (await errors).Replace(key, "<key>");
        TestContext.Out.WriteLine(said);
        Assert.That(validator.ExitCode, Is.Zero, said);
    }
}
