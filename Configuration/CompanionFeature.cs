namespace GamesDatabase.Api.Configuration;

public static class CompanionFeature
{
    // Fail closed on missing or malformed configuration.
    public static bool IsEnabled(IConfiguration configuration) =>
        string.Equals(configuration["Companion:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
}
