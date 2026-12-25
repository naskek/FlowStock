using System.Net;
using System.Net.Http;
using System.Text;
using FlowStock.App;

namespace FlowStock.Server.Tests.Wpf;

public sealed class WpfProductionPalletPlanningHeadersTests
{
    [Fact]
    public async Task OnlyPlanningRoutesCarryExistingMachineCredential()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FlowStock-pallet-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(Path.Combine(dir, "settings.json"));
        var server = new ServerSettings { BaseUrl = "http://127.0.0.1:7154", WpfAdminApiKey = "test-pallet-machine-key-at-least-32-chars" };
        settings.Save(new BackupSettings { Server = server });
        var expectedKey = WpfTrustedRequestHeaders.ReadAdminApiKey(server);
        var requests = new List<(string Path, bool HasCredential, bool MatchesCredential, bool HasActor)>();
        try
        {
            var service = new WpfProductionPalletApiService(settings, new FileLogger(Path.Combine(dir, "test.log")), () => new CapturingHandler(request =>
            {
                // Never include the actual configured credential in test output.
                var hasCredential = request.Headers.TryGetValues(WpfTrustedRequestHeaders.AdminKeyHeader, out var values);
                var matchesCredential = hasCredential && string.Equals(expectedKey, values!.Single(), StringComparison.Ordinal);
                requests.Add((request.RequestUri!.AbsolutePath, hasCredential, matchesCredential, request.Headers.Contains(WpfTrustedRequestHeaders.AuditActorHeader)));
            }));
            await service.TryPlanOrderAsync(10);
            await service.TryGetPrePlanCoveragePreviewAsync(10);
            await service.TryGetCancelPlanOptionsAsync(10);
            await service.TryCancelPlanAsync(10, new[] { 1L });
            await service.TryAdoptPlanFromInternalAsync(10, 30);
            await service.TryGetPrintRowsAsync(10);
            await service.TryMarkPrintedAsync(10, new[] { 1L });
            await service.TryFillPalletAsync(10, 10, "HU-TEST", "device");

            Assert.Equal(8, requests.Count);
            Assert.All(requests.Take(5), request => { Assert.True(request.HasCredential); Assert.True(request.MatchesCredential); Assert.True(request.HasActor); });
            Assert.All(requests.Skip(5), request => { Assert.False(request.HasCredential); Assert.False(request.HasActor); });
            Assert.Equal(new[]
            {
                "/api/orders/10/production-pallets/plan",
                "/api/orders/10/production-pallets/pre-plan-coverage-preview",
                "/api/orders/10/production-pallets/cancel-plan-options",
                "/api/orders/10/production-pallets/cancel-plan",
                "/api/orders/10/production-pallets/adopt-from-internal/30"
            }, requests.Take(5).Select(request => request.Path));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(dir)) File.Delete(file);
            Directory.Delete(dir);
        }
    }

    private sealed class CapturingHandler(Action<HttpRequestMessage> observe) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            observe(request);
            // No network access: verify outgoing headers and unchanged routing.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"ok\":false,\"error\":\"INVALID_SESSION\"}", Encoding.UTF8, "application/json")
            });
        }
    }
}
