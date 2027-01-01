using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Sources;

namespace GamesDatabase.Api.Application.Services;

public sealed class WishlistSourceRegistry
{
    private readonly Dictionary<string, (IWishlistSource Source, WishlistSourceInfo Info)> sources = new(StringComparer.Ordinal);
    private static readonly Regex IdPattern = new("^[a-z][a-z0-9-]{1,30}$", RegexOptions.CultureInvariant);
    private readonly ILogger<WishlistSourceRegistry> logger;
    private readonly WishlistLinkPolicy linkPolicy;
    private readonly TimeSpan timeout;
    private readonly Dictionary<string, (int Failures, DateTime Until)> health = new(StringComparer.Ordinal);
    private readonly object healthLock = new();

    public WishlistSourceRegistry(IConfiguration configuration, ILogger<WishlistSourceRegistry> logger, WishlistLinkPolicy? linkPolicy = null)
    {
        this.logger = logger;
        this.linkPolicy = linkPolicy ?? new WishlistLinkPolicy(configuration);
        timeout = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("Sources:TimeoutMilliseconds", 8000), 1, 8000));
        var directory = configuration["Sources:Directory"];
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
                Load(folder);
        }
        catch (Exception error)
        {
            logger.LogWarning("Wishlist modules could not be enumerated ({FailureType})", error.GetType().Name);
        }
    }

    public IReadOnlyList<WishlistSourceInfo> Sources => sources.Values.Select(value => value.Info).ToArray();
    public bool Contains(string? id) => id is not null && sources.ContainsKey(id);

    private void Load(string folder)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "module.json")));
            var assembly = manifest.RootElement.GetProperty("assembly").GetString();
            if (string.IsNullOrWhiteSpace(assembly) || Path.GetFileName(assembly) != assembly ||
                !assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var path = Path.GetFullPath(Path.Combine(folder, assembly));
            var context = new ModuleContext(path);
            foreach (var type in context.LoadFromAssemblyPath(path).GetTypes()
                         .Where(type => !type.IsAbstract && typeof(IWishlistSource).IsAssignableFrom(type)))
            {
                var source = (IWishlistSource)Activator.CreateInstance(type)!;
                var info = source.Info;
                if (info is null || info.Id is null || !IdPattern.IsMatch(info.Id) ||
                    info.Id is "steam" or "akp" or "ggdeals" || sources.ContainsKey(info.Id) ||
                    string.IsNullOrWhiteSpace(info.Name) || info.Name.Length > 120 || info.Badges is null ||
                    info.Badges.Count > 20 || info.Badges.Any(b => b is null || b.Id is null ||
                        !IdPattern.IsMatch(b.Id) || string.IsNullOrWhiteSpace(b.LabelEs) || b.LabelEs.Length > 120 ||
                        string.IsNullOrWhiteSpace(b.LabelEn) || b.LabelEn.Length > 120 ||
                        b.Tone is not ("good" or "caution" or "bad")) ||
                    info.Badges.Select(b => b.Id).Distinct(StringComparer.Ordinal).Count() != info.Badges.Count)
                    throw new InvalidDataException();
                sources.Add(info.Id, (source, info with { Badges = info.Badges.ToArray() }));
                logger.LogInformation("Wishlist module {SourceId} loaded", info.Id);
            }
        }
        catch (Exception error)
        {
            logger.LogWarning("Wishlist module was rejected ({FailureType})", error.GetType().Name);
        }
    }

    public async Task<WishlistSourceResult> FindAsync(string id, WishlistSourceQuery query, CancellationToken token)
    {
        if (!sources.TryGetValue(id, out var module)) return new("unavailable") { CheckedAt = DateTime.UtcNow };
        lock (healthLock)
            if (health.TryGetValue(id, out var state) && state.Until > DateTime.UtcNow)
                return new("unavailable") { CheckedAt = DateTime.UtcNow };
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            var result = await Task.Run(() => module.Source.FindAsync(query, deadline.Token), CancellationToken.None)
                .WaitAsync(deadline.Token);
            if (result is null || result.Status is not ("found" or "missing" or "review" or "unavailable") ||
                !ValidUrl(result.Url) || !ValidUrl(result.CoverUrl) ||
                result.BadgeId is not null && !module.Info.Badges.Any(b => b.Id == result.BadgeId) ||
                !linkPolicy.ValidModuleLinks(result.Links))
                return Failure(id);
            if (result.Status == "unavailable") return Failure(id);
            lock (healthLock) health.Remove(id);
            return result with
            {
                Size = Limit(result.Size),
                Edition = Limit(result.Edition),
                Tags = result.Tags?.Take(20).Select(Limit).Where(tag => tag is not null).Cast<string>().ToArray(),
                Links = linkPolicy.FilterModuleLinks(result.Links),
                CheckedAt = result.CheckedAt is { } date && date != default && date <= DateTime.UtcNow ? date : DateTime.UtcNow
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Wishlist module {SourceId} failed ({FailureType})", id, error.GetType().Name);
            return Failure(id);
        }
    }

    private WishlistSourceResult Failure(string id)
    {
        lock (healthLock)
        {
            var failures = health.GetValueOrDefault(id).Failures + 1;
            health[id] = failures >= 3 ? (0, DateTime.UtcNow.AddMinutes(5)) : (failures, default);
        }
        return new("unavailable") { CheckedAt = DateTime.UtcNow };
    }

    private static string? Limit(string? value) => value is null ? null : value[..Math.Min(value.Length, 120)];
    private static bool ValidUrl(string? value) => value is null || value.Length <= 2048 &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    private sealed class ModuleContext(string path) : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver resolver = new(path);
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IWishlistSource).Assembly.GetName().Name) return typeof(IWishlistSource).Assembly;
            var dependency = resolver.ResolveAssemblyToPath(name);
            return dependency is null ? null : LoadFromAssemblyPath(dependency);
        }
    }
}
