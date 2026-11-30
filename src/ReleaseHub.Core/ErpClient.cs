using System.Net;
using System.Net.Http.Json;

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
                try
                {
                    var receipt = await response.Content.ReadFromJsonAsync<ErpReceipt>(cancellationToken: ct);
                    if (receipt is not null && receipt.ReleaseId == request.ReleaseId &&
                        receipt.Revision == request.Revision && receipt.Version > request.ExpectedVersion)
                        return new ErpPublishResult(receipt, false, null);
                }
                catch (System.Text.Json.JsonException)
                {
                    return new ErpPublishResult(null, true, "ERP acknowledgement could not be read.");
                }

                return new ErpPublishResult(null, true, "ERP acknowledgement did not match the release.");
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
                return new ErpPublishResult(null, false, "The ERP revision changed. Import and review a fresh diff.");

            var retry = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
                retryAfter = date - now;
            return new ErpPublishResult(null, retry, $"ERP returned HTTP {(int)response.StatusCode}.", retryAfter);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ErpPublishResult(null, true, "ERP acknowledgement timed out.");
        }
        catch (HttpRequestException)
        {
            return new ErpPublishResult(null, true, "ERP connection failed before acknowledgement.");
        }
    }

    private static string AssemblyUrl(string id) => $"api/assemblies/{Uri.EscapeDataString(id)}";
}

public sealed record ErpPublishResult(ErpReceipt? Receipt, bool CanRetry, string? Error,
    TimeSpan? RetryAfter = null);
