namespace AiOps.Mcp.Tools.Linux;

internal static class LinuxServices
{
    public static IServiceCollection AddLinux(this IServiceCollection services, IConfiguration configuration)
        => services.Configure<LinuxOptions>(configuration.GetSection(LinuxOptions.SectionName))
            .AddSingleton<ILinuxExecutor, SshLinuxExecutor>();
}
