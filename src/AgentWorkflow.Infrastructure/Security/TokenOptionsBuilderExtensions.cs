using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Security;

public static class TokenOptionsBuilderExtensions
{
    public static OptionsBuilder<TokenOptions> ValidateTokenOnStart(this OptionsBuilder<TokenOptions> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TokenOptions>, TokenOptionsValidator>());
        return builder.ValidateOnStart();
    }
}
