using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ReleaseHub;

public sealed class ErpClient(HttpClient client)
{
    public async Task<ErpAssembly?> GetAssemblyAsync(string assemblyId, CancellationToken ct)
    {
        using var response = await client.GetAsync(AssemblyUrl(assemblyId), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ErpAssembly>(cancellationToken: ct);
    }

    public async Task<ErpPublishResult> PublishAsync(string assemblyId, ErpPublishRequest request,
        DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(AssemblyUrl(assemblyId) + "/publishes", request, ct);
            if (response.IsSuccessStatusCode)
            {
                var receipt = await ReadMatchingReceiptAsync(response, request, ct);
                return receipt is not null
                    ? new ErpPublishResult(receipt, false, null)
                    : new ErpPublishResult(null, true, "ERP acknowledgement was missing or invalid.", OutcomeUncertain: true);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
                return new ErpPublishResult(null, false, "The ERP revision changed. Import and review a fresh diff.");

            var retry = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
                retryAfter = date - now;
            var uncertain = response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500;
            return new ErpPublishResult(null, retry, $"ERP returned HTTP {(int)response.StatusCode}.", retryAfter, uncertain);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ErpPublishResult(null, true, "ERP acknowledgement timed out.", OutcomeUncertain: true);
        }
        catch (HttpRequestException)
        {
            return new ErpPublishResult(null, true, "ERP connection failed before acknowledgement.", OutcomeUncertain: true);
        }
    }

    public async Task<ErpReceipt?> FindReceiptAsync(string assemblyId, ErpPublishRequest request, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync($"{AssemblyUrl(assemblyId)}/receipts/{request.ReleaseId}", ct);
            return response.IsSuccessStatusCode ? await ReadMatchingReceiptAsync(response, request, ct) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static async Task<ErpReceipt?> ReadMatchingReceiptAsync(
        HttpResponseMessage response, ErpPublishRequest request, CancellationToken ct)
    {
        try
        {
            var receipt = await response.Content.ReadFromJsonAsync<ErpReceipt>(cancellationToken: ct);
            return receipt is not null && receipt.ReleaseId == request.ReleaseId &&
                receipt.Revision == request.Revision && receipt.Version > request.ExpectedVersion
                ? receipt
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string AssemblyUrl(string id) => $"api/assemblies/{Uri.EscapeDataString(id)}";
}

public sealed record ErpPublishResult(ErpReceipt? Receipt, bool CanRetry, string? Error,
    TimeSpan? RetryAfter = null, bool OutcomeUncertain = false);
