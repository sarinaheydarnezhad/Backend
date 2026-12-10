using System.Net;
using System.Text;
using System.Text.Json;
using Cent.Module;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Cent.Tests;

public sealed class CentGatewayTests
{
    [Theory]
    [InlineData("SANDBOX", "sandbox.zarinpal.com")]
    [InlineData("ZARINPAL", "payment.zarinpal.com")]
    public async Task Gateway_uses_order_environment_and_stored_rial_amount(string provider, string host)
    {
        var handler = new RecordingHandler("{\"data\":{\"code\":101,\"ref_id\":123456}}");
        var config = Configuration();
        var gateway = new CentGateway(new HttpClient(handler), config, new ProductionEnvironment());
        Assert.False(gateway.IsMock);
        var order = new CentOrder { Provider = provider, AmountRial = 250000, Authority = "A000000000000000000000000000000000001" };
        var verification = await gateway.Verify(order, default);
        Assert.Equal(101, verification.Code); Assert.Equal("123456", verification.Reference);
        Assert.Equal(host, handler.Uri!.Host);
        Assert.Equal(250000, JsonDocument.Parse(handler.Body!).RootElement.GetProperty("amount").GetInt64());
        Assert.Equal(host, new Uri(gateway.CheckoutUrl(order)).Host);
    }
    [Fact]
    public async Task Request_uses_rials_and_the_configured_callback_not_client_input()
    {
        var handler = new RecordingHandler("{\"data\":{\"code\":100,\"authority\":\"A000000000000000000000000000000000001\"}}");
        var gateway = new CentGateway(new HttpClient(handler), Configuration(), new ProductionEnvironment());
        var order = new CentOrder { Provider = "ZARINPAL", AmountRial = 1500000, Title = "Training" };
        await gateway.Request(order, "student@example.com", default);
        var json = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal("IRR", json.GetProperty("currency").GetString());
        Assert.Equal(1500000, json.GetProperty("amount").GetInt64());
        Assert.Equal("https://api.example/api/cent/v1/payments/callback", json.GetProperty("callback_url").GetString());
    }

    [Fact]
    public async Task Zibal_request_uses_storefront_callback_and_rial_amount()
    {
        var handler = new RecordingHandler("""{"result":100,"trackId":15966442233311}""");
        var gateway = new CentGateway(new HttpClient(handler), ZibalConfiguration(), new ProductionEnvironment());
        var order = new CentOrder { Provider = gateway.Provider, AmountRial = 160000, Title = "Course" };

        order.Authority = await gateway.Request(order, "student@example.com", default);

        Assert.Equal(CentGateway.ZibalProvider, order.Provider);
        Assert.Equal("https://gateway.zibal.ir/start/15966442233311", gateway.CheckoutUrl(order));
        Assert.Equal("https://gateway.zibal.ir/v1/request", handler.Uri!.AbsoluteUri);
        using var document = JsonDocument.Parse(handler.Body!);
        var json = document.RootElement;
        Assert.Equal(160000, json.GetProperty("amount").GetInt64());
        Assert.Equal(order.Id, json.GetProperty("orderId").GetGuid());
        Assert.Equal("https://cent.example/cent-s/checkout/zibal-callback", json.GetProperty("callbackUrl").GetString());
        Assert.False(json.TryGetProperty("email", out _));
    }

    [Fact]
    public async Task Zibal_inquires_after_an_already_verified_response()
    {
        var order = new CentOrder { Provider = CentGateway.ZibalProvider, AmountRial = 160000, Authority = "15966442233311" };
        var handler = new RecordingHandler("""{"result":201}""", VerifiedZibalResponse(order));
        var gateway = new CentGateway(new HttpClient(handler), ZibalConfiguration(), new ProductionEnvironment());

        var verification = await gateway.Verify(order, default);

        Assert.Equal(201, verification.Code);
        Assert.Equal("12312", verification.Reference);
        Assert.Equal("/v1/inquiry", handler.Uri!.AbsolutePath);
        using var document = JsonDocument.Parse(handler.Body!);
        Assert.Equal(15966442233311L, document.RootElement.GetProperty("trackId").GetInt64());
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(3, "CANCELLED")]
    [InlineData(5, "FAILED")]
    public async Task Zibal_uses_inquiry_to_distinguish_pending_from_terminal_results(int status, string? terminal)
    {
        var order = new CentOrder { Provider = CentGateway.ZibalProvider, AmountRial = 160000, Authority = "15966442233311" };
        var handler = new RecordingHandler("""{"result":202}""", VerifiedZibalResponse(order, status));
        var gateway = new CentGateway(new HttpClient(handler), ZibalConfiguration(), new ProductionEnvironment());

        var verification = await gateway.Verify(order, default);

        Assert.Null(verification.Reference);
        Assert.Equal(terminal, verification.TerminalStatus);
    }

    [Fact]
    public async Task Zibal_rejects_mismatched_amount_order_and_missing_live_reference()
    {
        var order = new CentOrder { Provider = CentGateway.ZibalProvider, AmountRial = 160000, Authority = "15966442233311" };
        var results = new[] {
            VerifiedZibalResponse(order, amount: 1), VerifiedZibalResponse(order, orderId: Guid.NewGuid()),
            VerifiedZibalResponse(order, reference: null)
        };
        foreach (var response in results) {
            var gateway = new CentGateway(new HttpClient(new RecordingHandler(response)), ZibalConfiguration(), new ProductionEnvironment());
            var error = await Assert.ThrowsAsync<CentException>(() => gateway.Verify(order, default));
            Assert.Equal("gateway_invalid_response", error.Code);
        }
    }

    [Fact]
    public void Zibal_sandbox_and_placeholder_merchant_are_unavailable_in_production()
    {
        var config = ZibalConfiguration();
        var gateway = new CentGateway(new HttpClient(new RecordingHandler("null")), config, new ProductionEnvironment());
        config["Cent:Payments:Zibal:UseSandbox"] = "true";
        Assert.Throws<CentException>(() => gateway.CheckReady(gateway.Provider, 1000));
        config["Cent:Payments:Zibal:UseSandbox"] = "false";
        config["Cent:Payments:Zibal:MerchantId"] = "zibal";
        Assert.Throws<CentException>(() => gateway.CheckReady(gateway.Provider, 1000));
    }

    private static string VerifiedZibalResponse(CentOrder order, int status = 1, long? amount = null, Guid? orderId = null, int? reference = 12312) =>
        JsonSerializer.Serialize(new { result = 100, status, amount = amount ?? order.AmountRial, orderId = orderId ?? order.Id, refNumber = reference });

    private static IConfiguration ZibalConfiguration()
    {
        var config = Configuration();
        config["Cent:Payments:Provider"] = "Zibal";
        config["Cent:Payments:Zibal:MerchantId"] = "test-merchant-placeholder";
        return config;
    }
    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["Cent:Payments:MerchantId"] = Guid.NewGuid().ToString(), ["Cent:Payments:AllowDevelopmentMock"] = "true",
        ["Cent:Payments:Sandbox"] = "false", ["Cent:ClientBaseUrl"] = "https://cent.example/cent-s", ["Cent:PublicApiBaseUrl"] = "https://api.example"
    }).Build();
    private sealed class RecordingHandler(params string[] payloads) : HttpMessageHandler
    {
        private readonly Queue<string> responses = new(payloads);
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uri = request.RequestUri; Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent(responses.Dequeue(), Encoding.UTF8, "application/json") };
        }
    }
    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Cent.Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
