using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public static class ObsidianOptionsBuilderExtensions
{
    public static OptionsBuilder<ObsidianOptions> ValidateObsidianOnStart(this OptionsBuilder<ObsidianOptions> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ObsidianOptions>, ObsidianOptionsValidator>());
        return builder.ValidateOnStart();
    }
}
