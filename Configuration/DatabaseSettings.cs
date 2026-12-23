namespace GamesDatabase.Api.Configuration;

public class DatabaseSettings
{
    public const string SectionName = "DatabaseSettings";

    public string DatabasePath { get; set; } = "../gamesdatabase.db";
    public bool EnableSensitiveDataLogging { get; set; } = false;
    /// <summary>WAL or DELETE. Stored in the database file and applied at startup.</summary>
    public string JournalMode { get; set; } = "WAL";
}