using System.Net.Http.Json;
using ATProtoNet.Serialization;
using Microsoft.Extensions.Logging;

namespace ATProtoNet.Server.Spaces;

// How one notification ended: Retry for a failure that may pass, Refused for one that will not.
internal enum SpaceDeliveryOutcome { Delivered, Retry, Refused }

// What the space server's outbound notifications have in common: posting one, telling a failure that may
// pass from one that will not, and spacing retries out.
internal static class SpaceDelivery
{
    // Posts body to url, reporting how it ended. Nothing the receiver does throws: its endpoint is of its
    // own choosing, so one that fails must not stop a delivery to anyone else.
    //
    // sign: Adds the request's authentication, if it has any.
    public static async Task<SpaceDeliveryOutcome> PostAsync<TBody>(
        HttpClient client, Uri url, TBody body, Action<HttpRequestMessage>? sign, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(body, options: AtProtoJsonDefaults.Options),
            };
            sign?.Invoke(request);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return SpaceDeliveryOutcome.Delivered;

            logger.LogWarning("Notifying {Url} answered {Status}.", url, (int)response.StatusCode);
            return (int)response.StatusCode is 408 or 425 or 429 or 500 or 502 or 503 or 504 or 522 or 524 // As the reference does.
                ? SpaceDeliveryOutcome.Retry
                : SpaceDeliveryOutcome.Refused;
        }
        // An HttpClient timeout surfaces as a cancellation nobody asked for, and counts as a failure.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Notifying {Url} failed.", url);
            return SpaceDeliveryOutcome.Retry;
        }
    }

    // The delay before retry number attempt (from 0): doubling from baseDelay up to maxDelay, with 50 to
    // 100 % jitter.
    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay, TimeSpan maxDelay) =>
        Math.Min(baseDelay.TotalSeconds * Math.Pow(2, attempt), maxDelay.TotalSeconds) * (0.5 + Random.Shared.NextDouble() / 2) * TimeSpan.FromSeconds(1);
}
