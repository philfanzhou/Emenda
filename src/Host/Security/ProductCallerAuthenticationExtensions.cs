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

        // The legacy path opts into dynamic callers and supplies the first PostgreSQL import.
        var dynamicPath = configuration["Emenda:Security:DynamicCallers:Path"];
        if (!string.IsNullOrWhiteSpace(dynamicPath))
            services.AddSingleton(provider => new DynamicCallerStore(
                dynamicPath, provider.GetRequiredService<ILogger<DynamicCallerStore>>()));
        services.AddSingleton<CallerRegistry>();
        services.AddSingleton<ServiceMantle.ApiKey.ICallerSource, ProductCallerSource>();
        services.AddServiceMantleApiKey(ReviewAccess.Catalog, ProductCallerAuthenticationOptions.ApiKeyHeaderName);
        Console.WriteLine(string.IsNullOrWhiteSpace(dynamicPath)
            ? "Emenda caller import path: (disabled; Emenda:Security:DynamicCallers:Path is empty)"
            : $"Emenda caller import path: {dynamicPath}");

        return services;
    }
}