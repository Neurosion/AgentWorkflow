namespace AgentWorkflow.Application.Security;

// The one place a bad token becomes refusal text: the server's per-call filter and startup's credential check both ask here.
internal static class TokenRefusal
{
    // The refusal text, or check's own problem, or null.
    public static string? Of(Func<string?> check)
    {
        try
        {
            return check();
        }
        catch (InvalidTokenException e)
        {
            return e.Message;
        }
    }
}
