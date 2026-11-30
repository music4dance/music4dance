using System.Text.Json;

using Azure;
using Azure.Storage.Queues;

using m4dApi;

namespace m4d.PublicApi;

/// <summary>A message read from the unmatched queue. Message is null when it couldn't be parsed.</summary>
public record ReceivedUnmatched(string MessageId, string PopReceipt, long DequeueCount, UnmatchedMessage Message);

/// <summary>
/// m4d-api's unmatched queue, which the web app drains into its review table. The API writes it;
/// the web app only reads and deletes (Storage Queue Data Message Processor).
/// </summary>
public interface IPartnerUnmatchedQueue
{
    /// <summary>False when PartnerApi:UnmatchedQueueUri isn't set (local development, typically).</summary>
    bool IsConnected { get; }

    /// <summary>
    /// Up to <paramref name="max"/> (at most 32) messages, hidden from other readers until
    /// <paramref name="visibility"/> passes or they're deleted.
    /// </summary>
    Task<IReadOnlyList<ReceivedUnmatched>> Receive(int max, TimeSpan visibility, CancellationToken cancellationToken);

    Task Delete(ReceivedUnmatched message, CancellationToken cancellationToken);
}

public class PartnerUnmatchedQueue(QueueClient queue) : IPartnerUnmatchedQueue
{
    public bool IsConnected => true;

    public async Task<IReadOnlyList<ReceivedUnmatched>> Receive(int max, TimeSpan visibility,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await queue.ReceiveMessagesAsync(Math.Clamp(max, 1, 32), visibility, cancellationToken);
            return [.. response.Value.Select(m => new ReceivedUnmatched(
                m.MessageId, m.PopReceipt, m.DequeueCount, Parse(m.Body.ToString())))];
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // The API creates the queue on its first flush; before then there's nothing to drain
            return [];
        }
    }

    public async Task Delete(ReceivedUnmatched message, CancellationToken cancellationToken) =>
        _ = await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, cancellationToken);

    public static UnmatchedMessage Parse(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<UnmatchedMessage>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public class UnconnectedPartnerUnmatchedQueue : IPartnerUnmatchedQueue
{
    public bool IsConnected => false;

    public Task<IReadOnlyList<ReceivedUnmatched>> Receive(int max, TimeSpan visibility,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReceivedUnmatched>>([]);

    public Task Delete(ReceivedUnmatched message, CancellationToken cancellationToken) => Task.CompletedTask;
}
