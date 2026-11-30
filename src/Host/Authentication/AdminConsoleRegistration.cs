namespace Emenda.Host.Authentication;

public static class AdminConsoleRegistration
{
    internal const int TicketCapacity = 256;

    public static IServiceCollection AddEmendaAdminConsole(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var settings = AdminConsoleSettings.Read(configuration);
        services.AddSingleton(settings);
        return settings.Available ? StandardOidc.Add(services, settings) : services;
    }
}
