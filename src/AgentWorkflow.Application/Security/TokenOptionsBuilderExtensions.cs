using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Application.Security;

public static class TokenOptionsBuilderExtensions
{
    public static OptionsBuilder<TokenOptions> ValidateTokenOnStart(this OptionsBuilder<TokenOptions> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TokenOptions>, TokenOptionsValidator>());
        return builder.ValidateOnStart();
    }

    public static IServiceCollection AddTokenValidation(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<TokenOptions>().Bind(section).ValidateTokenOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ITokenValidator>(sp => SignedTokenValidator.Ecdsa(sp.GetRequiredService<IOptions<TokenOptions>>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    // Checked on start: its private key, not the public key a server needs.
    public static IServiceCollection AddTokenMinting(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<TokenOptions>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TokenOptions>, MinterOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ITokenMinter>(sp => SignedTokenMinter.Ecdsa(sp.GetRequiredService<IOptions<TokenOptions>>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
