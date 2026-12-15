using Microsoft.Extensions.Caching.Memory;

namespace Chummer.Run.Api.Services;

// Store only short-lived, random form IDs. A consumed or expired ID (including
// every ID from before a restart) can never authorize another send.
public sealed class ContactFormTickets : IDisposable
{
    private readonly MemoryCache _tickets = new(new MemoryCacheOptions { SizeLimit = 8192 });

    public Guid Issue()
    {
        Guid ticket = Guid.NewGuid();
        _tickets.Set(ticket, true, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2)
        });
        return ticket;
    }

    public bool TryConsume(Guid ticket)
    {
        lock (_tickets)
        {
            if (!_tickets.TryGetValue(ticket, out _))
                return false;
            _tickets.Remove(ticket);
            return true;
        }
    }

    public void Dispose() => _tickets.Dispose();
}
