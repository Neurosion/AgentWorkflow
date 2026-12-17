using Microsoft.IdentityModel.JsonWebTokens;

namespace AgentWorkflow.Application.Security;

// The claim names on the wire, shared by every minter and validator.
internal static class TokenClaimsJwt
{
    public const string WorkflowId = "workflowId";
    private const string Role = "role";
    private const string Actor = "actor";
    private const string Item = "item";

    public static Dictionary<string, object> ToPayload(TokenClaims claims)
    {
        var payload = new Dictionary<string, object> { [WorkflowId] = claims.WorkflowId };
        Add(payload, Role, claims.Role);
        Add(payload, Actor, claims.Actor);
        Add(payload, Item, claims.Item);
        return payload;
    }

    // Null when the workflow claim is missing.
    public static TokenClaims? FromJwt(JsonWebToken jwt) =>
        jwt.TryGetClaim(WorkflowId, out var workflowId) && !string.IsNullOrEmpty(workflowId.Value)
            ? new TokenClaims(workflowId.Value, Optional(jwt, Role), Optional(jwt, Actor), Optional(jwt, Item), new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero))
            : null;

    private static string? Optional(JsonWebToken jwt, string name) => jwt.TryGetClaim(name, out var claim) ? claim.Value : null;

    private static void Add(Dictionary<string, object> payload, string name, string? value)
    {
        if (value is not null)
        {
            payload[name] = value;
        }
    }
}
