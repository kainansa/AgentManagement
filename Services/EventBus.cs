using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace ChatManagement.Services;

public class EventBus
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void Publish(string eventType, object? payload = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = eventType,
            timestamp = DateTime.UtcNow.ToString("o"),
            data = payload
        });
        foreach (var (_, channel) in _subscribers)
        {
            channel.Writer.TryWrite(json);
        }
    }

    public void CompleteAll()
    {
        foreach (var (id, channel) in _subscribers)
        {
            channel.Writer.TryComplete();
            _subscribers.TryRemove(id, out _);
        }
    }
}
