using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace Cent.Module;

public sealed record CentPaymentVerification(int Code, string? Reference, string? TerminalStatus = null);

internal sealed class CentZibalGateway(HttpClient http, string merchant)
{
    private const string Host = "https://gateway.zibal.ir";
    internal const string SandboxMerchant = "zibal";

    internal static void CheckAmount(long amountRial) => CentModule.Check(amountRial is >= 1_000 and <= 4_000_000_000,
        "مبلغ قابل پرداخت در درگاه زیبال باید بین ۱۰۰ تا ۴۰۰ میلیون تومان باشد.", 422, "gateway_amount_out_of_range");

    internal static bool TryTrackId(string? value, out long trackId)
    {
        trackId = 0;
        return value is { Length: > 0 and <= 19 } && value[0] != '0' && value.All(char.IsAsciiDigit) &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out trackId);
    }

    internal static string StartUrl(string? authority) => TryTrackId(authority, out _)
        ? Host + "/start/" + authority
        : throw CentGateway.InvalidResponse();

    internal async Task<string> Request(CentOrder order, string callbackUrl, CancellationToken ct)
    {
        CheckAmount(order.AmountRial);
        var (response, result) = await Post("request", new {
            merchant, amount = order.AmountRial, callbackUrl, description = order.Title, orderId = order.Id
        }, ct);
        CentModule.Check(result == 100, "درگاه زیبال درخواست پرداخت را نپذیرفت. دوباره تلاش کنید.", 502, "gateway_rejected");
        if (!TryInt64(response, "trackId", out var trackId) || trackId <= 0) throw CentGateway.InvalidResponse();
        return trackId.ToString(CultureInfo.InvariantCulture);
    }

    internal async Task<CentPaymentVerification> Verify(CentOrder order, CancellationToken ct)
    {
        if (!TryTrackId(order.Authority, out var trackId)) throw CentGateway.InvalidResponse();
        var request = new { merchant, trackId };
        var (response, result) = await Post("verify", request, ct);
        if (result == 100) return new(result, VerifiedReference(response, order));
        if (result is not (201 or 202)) return new(result, null);

        // A repeated verification can return only a result code. Inquiry also distinguishes
        // a cancellation or a failed payment from a transaction still awaiting payment.
        var (inquiry, inquiryResult) = await Post("inquiry", request, ct);
        if (inquiryResult != 100) throw CentGateway.InvalidResponse();
        var status = CheckOrder(inquiry, order);
        if (status == 1) return new(result, VerifiedReference(inquiry, order));
        if (result == 201) throw CentGateway.InvalidResponse();
        var terminal = status switch {
            3 => "CANCELLED",
            >= 4 and <= 12 or 15 or 18 or 21 => "FAILED",
            _ => null
        };
        return new(result, null, terminal);
    }

    private static long CheckOrder(JsonElement response, CentOrder order)
    {
        if (!TryInt64(response, "status", out var status) ||
            !TryInt64(response, "amount", out var amount) || amount != order.AmountRial ||
            !response.TryGetProperty("orderId", out var orderId) || orderId.ValueKind != JsonValueKind.String ||
            !orderId.TryGetGuid(out var id) || id != order.Id) throw CentGateway.InvalidResponse();
        return status;
    }

    private static string VerifiedReference(JsonElement response, CentOrder order)
    {
        if (CheckOrder(response, order) != 1 || !response.TryGetProperty("refNumber", out var reference))
            throw CentGateway.InvalidResponse();
        // Zibal's test merchant verifies payments without issuing a bank reference.
        if (reference.ValueKind == JsonValueKind.Null && order.Provider == CentGateway.ZibalSandboxProvider)
            return order.Authority!;
        if (reference.ValueKind is JsonValueKind.Number or JsonValueKind.String && TryTrackId(reference.ToString(), out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        throw CentGateway.InvalidResponse();
    }

    private async Task<(JsonElement Response, int Result)> Post<T>(string operation, T request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"{Host}/v1/{operation}", request, ct);
        var payload = await CentGateway.ReadResponse(response, ct);
        if (!TryInt64(payload, "result", out var result) || result is < int.MinValue or > int.MaxValue)
            throw CentGateway.InvalidResponse();
        return (payload, (int)result);
    }

    private static bool TryInt64(JsonElement payload, string key, out long number)
    {
        number = 0;
        return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }
}
