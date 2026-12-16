namespace Emenda.Host.Security;

public static class ProductCallerAuthenticationExtensions
{
    public static IServiceCollection AddProductCallerAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(ProductCallerAuthenticationOptions.SectionName);
        services.Configure<ProductCallerAuthenticationOptions>(section);

        var options = section.Get<ProductCallerAuthenticationOptions>()
            ?? new ProductCallerAuthenticationOptions();
        if (options.ValidCallers.Count == 0)
            throw new InvalidOperationException(
                $"Emenda requires at least one caller credential under {ProductCallerAuthenticationOptions.SectionName}:Callers (Name + ApiKey).");

        // The dynamic caller file is optional: without a configured path the
        // effective caller set is exactly the static configuration. The path
        // is typically volume-mounted so credentials survive redeploys.
        var dynamicPath = configuration["Emenda:Security:DynamicCallers:Path"];
        if (!string.IsNullOrWhiteSpace(dynamicPath))
            services.AddSingleton(provider => new DynamicCallerStore(
                dynamicPath, provider.GetRequiredService<ILogger<DynamicCallerStore>>()));
        services.AddSingleton<CallerRegistry>();
        Console.WriteLine(string.IsNullOrWhiteSpace(dynamicPath)
            ? "Emenda dynamic caller file: (disabled; Emenda:Security:DynamicCallers:Path is empty)"
            : $"Emenda dynamic caller file: {dynamicPath}");

        return services;
    }
}