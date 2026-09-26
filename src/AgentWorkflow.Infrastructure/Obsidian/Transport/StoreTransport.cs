using AgentWorkflow.Domain.Persistence;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public static class StoreTransport
{
    // HttpRequestException covers refused, DNS, TLS (inner AuthenticationException) and non-success statuses (401/403/5xx).
    public static async Task<T> GuardAsync<T>(Func<Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return await call();
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException)
        {
            throw new StoreUnavailableException(e);
        }
    }
}
