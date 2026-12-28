using Microsoft.EntityFrameworkCore;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;

namespace GamesDatabase.Api.Application.Services;

public class UserService : IUserService
{
    private readonly GamesDbContext _context;
    private readonly IAuthService _authService;
    private readonly ILogger<UserService> _logger;

    public UserService(GamesDbContext context, IAuthService authService, ILogger<UserService> logger)
    {
        _context = context;
        _authService = authService;
        _logger = logger;
    }

    public async Task<List<UserDto>> GetUsersAsync(int currentUserId)
    {
        var users = await _context.Users
            .OrderBy(u => u.Username)
            .Select(u => new UserDto
            {
                Id = u.Id,
                Username = u.Username,
                Email = u.Email,
                Role = u.Role.ToString(),
                IsDefault = u.IsDefault,
                HasPassword = u.PasswordHash != null,
                UseScoreColors = u.UseScoreColors,
                ScoreProvider = u.ScoreProvider,
                ShowPriceComparisonIcon = u.ShowPriceComparisonIcon,
                TutorialEnabled = u.TutorialEnabled,
                PreferredLanguage = u.PreferredLanguage,
                AvatarUrl = u.AvatarUrl,
                SteamId = u.SteamId,
                SteamNickname = u.SteamNickname,
                SteamAvatarUrl = u.SteamAvatarUrl,
                SteamLinkedAt = u.SteamLinkedAt,
                CreatedAt = u.CreatedAt,
                UpdatedAt = u.UpdatedAt
            })
            .ToListAsync();

        return users;
    }

    public async Task<CatalogServiceResult<UserDto>> GetUserByIdAsync(int id, int currentUserId)
    {
        var currentUser = await _context.Users.FindAsync(currentUserId);
        if (currentUser == null)
            return CatalogServiceResult<UserDto>.NotFoundResult("Current user not found");

        if (currentUser.Role != UserRole.Admin && currentUser.Id != id)
            return new CatalogServiceResult<UserDto> { StatusCode = 403, Error = "Access denied. You can only view your own profile." };

        var user = await _context.Users.FindAsync(id);
        if (user == null)
            return CatalogServiceResult<UserDto>.NotFoundResult($"User with ID {id} not found");

        return CatalogServiceResult<UserDto>.Ok(new UserDto
        {
            Id = user.Id,
            Username = user.Username,
            Email = user.Email,
            Role = user.Role.ToString(),
            IsDefault = user.IsDefault,
            HasPassword = user.PasswordHash != null,
            UseScoreColors = user.UseScoreColors,
            ScoreProvider = user.ScoreProvider,
            ShowPriceComparisonIcon = user.ShowPriceComparisonIcon,
            TutorialEnabled = user.TutorialEnabled,
            PreferredLanguage = user.PreferredLanguage,
            AvatarUrl = user.AvatarUrl,
            SteamId = user.SteamId,
            SteamNickname = user.SteamNickname,
            SteamAvatarUrl = user.SteamAvatarUrl,
            SteamLinkedAt = user.SteamLinkedAt,
            CreatedAt = user.CreatedAt,
            UpdatedAt = user.UpdatedAt
        });
    }

    public async Task<CatalogServiceResult<UserDto>> CreateUserAsync(CreateUserRequest request, int currentUserId)
    {
        var currentUser = await _context.Users.FindAsync(currentUserId);
        if (currentUser == null || currentUser.Role != UserRole.Admin)
            return new CatalogServiceResult<UserDto> { StatusCode = 403, Error = "Admin access required" };

        if (request.PreferredLanguage is not (null or "en" or "es"))
            return CatalogServiceResult<UserDto>.BadRequest("invalidPreferredLanguage");

        var username = request.Username.Trim();
        if (username.Length == 0)
            return CatalogServiceResult<UserDto>.BadRequest("Username required");
        if (await IsIdentifierTakenAsync(username, null))
            return CatalogServiceResult<UserDto>.BadRequest("Username already exists");

        var email = NormalizeEmail(request.Email);
        if (email is not null && !IsEmail(email))
            return CatalogServiceResult<UserDto>.BadRequest("Invalid email");
        if (email is not null && await IsIdentifierTakenAsync(email, null))
            return CatalogServiceResult<UserDto>.BadRequest("Email already in use");

        if (!Enum.TryParse<UserRole>(request.Role, true, out var role))
            return CatalogServiceResult<UserDto>.BadRequest("Invalid role. Must be 'Admin' or 'Standard'");

        var newUser = new User
        {
            Username = username,
            Email = email,
            Role = role,
            TutorialEnabled = request.TutorialEnabled,
            PreferredLanguage = request.PreferredLanguage,
            PasswordHash = !string.IsNullOrEmpty(request.Password)
                ? _authService.HashPassword(request.Password)
                : null
        };

        _context.Users.Add(newUser);
        await _context.SaveChangesAsync();

        await SeedUserDefaultDataAsync(newUser.Id, newUser.PreferredLanguage);

        return CatalogServiceResult<UserDto>.Ok(new UserDto
        {
            Id = newUser.Id,
            Username = newUser.Username,
            Email = newUser.Email,
            Role = newUser.Role.ToString(),
            IsDefault = newUser.IsDefault,
            HasPassword = newUser.PasswordHash != null,
            UseScoreColors = newUser.UseScoreColors,
            ScoreProvider = newUser.ScoreProvider,
            ShowPriceComparisonIcon = newUser.ShowPriceComparisonIcon,
            TutorialEnabled = newUser.TutorialEnabled,
            PreferredLanguage = newUser.PreferredLanguage,
            CreatedAt = newUser.CreatedAt,
            UpdatedAt = newUser.UpdatedAt
        });
    }

    public async Task<CatalogServiceResult> UpdateUserAsync(int id, UpdateUserRequest request, int currentUserId)
    {
        var currentUser = await _context.Users.FindAsync(currentUserId);
        if (currentUser == null)
            return CatalogServiceResult.NotFoundResult("Current user not found");

        if (currentUser.Role != UserRole.Admin && currentUser.Id != id)
            return new CatalogServiceResult { StatusCode = 403, Error = "Access denied" };

        var user = await _context.Users.FindAsync(id);
        if (user == null)
            return CatalogServiceResult.NotFoundResult($"User with ID {id} not found");

        if (request.PreferredLanguage is not (null or "en" or "es"))
            return CatalogServiceResult.BadRequest("invalidPreferredLanguage");

        // The owner and an admin can both set it; an empty value removes it.
        if (request.Email != null)
        {
            var email = NormalizeEmail(request.Email);
            if (email is not null && !IsEmail(email))
                return CatalogServiceResult.BadRequest("Invalid email");
            if (email is not null && await IsIdentifierTakenAsync(email, id))
                return CatalogServiceResult.BadRequest("Email already in use");
            user.Email = email;
        }

        if (request.AvatarUrl != null)
        {
            if (request.AvatarUrl.Length > 0 && !UserAvatar.IsValid(request.AvatarUrl))
                return CatalogServiceResult.BadRequest("Invalid avatar");
            user.AvatarUrl = request.AvatarUrl.Length > 0 ? request.AvatarUrl : null;
        }

        if (currentUser.Role == UserRole.Admin)
        {
            if (request.Username != null)
            {
                var username = request.Username.Trim();
                if (username.Length == 0)
                    return CatalogServiceResult.BadRequest("Username required");
                if (await IsIdentifierTakenAsync(username, id))
                    return CatalogServiceResult.BadRequest("Username already exists");

                user.Username = username;
            }

            if (request.Role != null)
            {
                if (!Enum.TryParse<UserRole>(request.Role, true, out var newRole))
                    return CatalogServiceResult.BadRequest("Invalid role. Must be 'Admin' or 'Standard'");

                if (user.Role == UserRole.Admin && newRole != UserRole.Admin)
                {
                    var adminCount = await _context.Users.CountAsync(u => u.Role == UserRole.Admin);
                    if (adminCount <= 1)
                        return CatalogServiceResult.BadRequest("Cannot change role. At least one admin must exist");
                }

                user.Role = newRole;
            }
        }

        if (request.UseScoreColors.HasValue)
        {
            user.UseScoreColors = request.UseScoreColors.Value;
        }

        if (request.ScoreProvider != null)
        {
            user.ScoreProvider = request.ScoreProvider;
        }

        if (request.ShowPriceComparisonIcon.HasValue)
        {
            user.ShowPriceComparisonIcon = request.ShowPriceComparisonIcon.Value;
        }

        // An admin and the account owner can both make a new choice. Omitting the
        // language preserves it; reading a browser preference never writes it back.
        if (request.PreferredLanguage is not null)
            user.PreferredLanguage = request.PreferredLanguage;

        if (request.TutorialEnabled.HasValue)
        {
            if (request.TutorialEnabled.Value && !user.TutorialEnabled)
            {
                var state = await _context.OnboardingStates.SingleOrDefaultAsync(value => value.UserId == id);
                if (state is not null) { state.Step = "welcome"; state.CompletedVersion = null; state.Revision++; state.UpdatedAt = DateTime.UtcNow; }
            }
            user.TutorialEnabled = request.TutorialEnabled.Value;
        }

        await _context.SaveChangesAsync();

        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult> DeleteUserAsync(int id, int currentUserId)
    {
        var currentUser = await _context.Users.FindAsync(currentUserId);
        if (currentUser == null || currentUser.Role != UserRole.Admin)
            return new CatalogServiceResult { StatusCode = 403, Error = "Admin access required" };

        var user = await _context.Users.FindAsync(id);
        if (user == null)
            return CatalogServiceResult.NotFoundResult($"User with ID {id} not found");

        if (user.IsDefault)
            return CatalogServiceResult.BadRequest("Cannot delete default admin user");

        if (user.Role == UserRole.Admin)
        {
            var adminCount = await _context.Users.CountAsync(u => u.Role == UserRole.Admin);
            if (adminCount <= 1)
                return CatalogServiceResult.BadRequest("Cannot delete last admin user");
        }

        _context.Users.Remove(user);
        await _context.SaveChangesAsync();

        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult> ChangePasswordAsync(int id, ChangePasswordRequest request, int currentUserId, string? currentSessionId = null)
    {
        var currentUser = await _context.Users.FindAsync(currentUserId);
        if (currentUser == null)
            return CatalogServiceResult.NotFoundResult("Current user not found");

        var targetUser = await _context.Users.FindAsync(id);
        if (targetUser == null)
            return CatalogServiceResult.NotFoundResult($"User with ID {id} not found");

        if (currentUser.Role != UserRole.Admin && currentUser.Id != id)
            return new CatalogServiceResult { StatusCode = 403, Error = "Access denied" };

        if (currentUser.Role == UserRole.Standard && targetUser.Role == UserRole.Admin && targetUser.Id != currentUser.Id)
            return new CatalogServiceResult { StatusCode = 403, Error = "Access denied" };

        targetUser.PasswordHash = !string.IsNullOrEmpty(request.NewPassword)
            ? _authService.HashPassword(request.NewPassword)
            : null;

        await _context.SaveChangesAsync();
        // A new password signs the account out everywhere else.
        await _authService.RevokeOtherSessionsAsync(id, currentUser.Id == id ? currentSessionId : null);

        return CatalogServiceResult.Ok();
    }

    private static string? NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLower();

    private static bool IsEmail(string email) =>
        System.Net.Mail.MailAddress.TryCreate(email, out var parsed) && parsed.Address == email && !email.Any(char.IsWhiteSpace);

    /// <summary>Usernames and emails share one namespace, so a sign-in can never be ambiguous.</summary>
    private Task<bool> IsIdentifierTakenAsync(string identifier, int? exceptUserId)
    {
        var value = identifier.Trim().ToLower();
        return _context.Users.AnyAsync(u => u.Id != exceptUserId && (u.Username.ToLower() == value || u.Email == value));
    }

    public async Task<bool> HealthCheckAsync()
    {
        return await _context.Database.CanConnectAsync();
    }

    public async Task<SetupStatusDto> GetSetupStatusAsync()
    {
        // The bootstrap admin is seeded as IsDefault with a null password hash.
        // Once it gains a password (or is removed/renamed), setup is considered
        // complete and the default-credentials hint must no longer be offered.
        var defaultAdmin = await _context.Users
            .Where(u => u.IsDefault && u.Role == UserRole.Admin && u.PasswordHash == null)
            .Select(u => new { u.Username })
            .FirstOrDefaultAsync();

        return new SetupStatusDto
        {
            DefaultCredentialsAvailable = defaultAdmin != null,
            DefaultUsername = defaultAdmin?.Username,
        };
    }

    private async Task SeedUserDefaultDataAsync(int userId, string? language)
    {
        string Label(string english, string spanish) => language == "es" ? spanish : english;
        // Changing the interface language later must not rename saved catalog entries.
        string ReplayLabel(string english, string spanish) => language == "en" ? english : spanish;
        var platforms = new List<GamePlatform>
        {
            new() { Name = "Steam", Color = "#2a475e", SortOrder = 1, UserId = userId },
            new() { Name = "Epic Games", Color = "#2F2D2E", SortOrder = 2, UserId = userId },
            new() { Name = "GOG", Color = "#c99aff", SortOrder = 3, UserId = userId },
            new() { Name = "Itch.io", Color = "#de4660", SortOrder = 4, UserId = userId },
            new() { Name = "EA", Color = "#EA2020", SortOrder = 5, UserId = userId },
            new() { Name = "Ubisoft", Color = "#1472F1", SortOrder = 6, UserId = userId },
            new() { Name = "Battle.net", Color = "#009AE4", SortOrder = 7, UserId = userId },
            new() { Name = Label("Emulator", "Emulador"), Color = "#d12e2e", SortOrder = 8, UserId = userId },
            new() { Name = "Nintendo Switch", Color = "#fe0016", SortOrder = 9, UserId = userId }
        };

        var statuses = new List<GameStatus>
        {
            new() { Name = Label("Pending", "Pendiente"), Color = "#be9c23", SortOrder = 1, UserId = userId },
            new() { Name = Label("Next up", "Lo próximo"), Color = "#793e77", SortOrder = 2, UserId = userId },
            new() { Name = Label("Playing", "Jugando"), Color = "#61afef", SortOrder = 3, IsDefault = true, StatusType = SpecialStatusType.Playing, UserId = userId },
            new() { Name = Label("Done", "Terminado"), Color = "#3fc20f", SortOrder = 4, UserId = userId },
            new() { Name = Label("Abandoned", "Abandonado"), Color = "#b91d1d", SortOrder = 5, UserId = userId },
            new() { Name = Label("Not fulfilled", "Sin completar"), Color = "#919191", SortOrder = 6, IsDefault = true, StatusType = SpecialStatusType.NotFulfilled, UserId = userId }
        };

        var playWiths = new List<GamePlayWith>
        {
            new() { Name = "Solo", Color = "#24c2b7", SortOrder = 1, UserId = userId },
            new() { Name = Label("Friends", "Amigos"), Color = "#ab32ec", SortOrder = 2, UserId = userId },
            new() { Name = Label("Family", "Familia"), Color = "#099012", SortOrder = 3, UserId = userId }
        };

        var playedStatuses = new List<GamePlayedStatus>
        {
            new() { Name = Label("None", "Nada"), Color = "#b5b5b5", SortOrder = 1, UserId = userId },
            new() { Name = Label("Some", "Un poco"), Color = "#873ed0", SortOrder = 2, UserId = userId },
            new() { Name = Label("Almost", "Casi"), Color = "#cc1eb5", SortOrder = 3, UserId = userId },
            new() { Name = Label("Completed", "Completado"), Color = "#2ed42b", SortOrder = 4, UserId = userId },
            new() { Name = Label("Abandoned", "Abandonado"), Color = "#a60808", SortOrder = 5, UserId = userId }
        };

        if (!await _context.GamePlatforms.AnyAsync(p => p.UserId == userId))
        {
            _context.GamePlatforms.AddRange(platforms);
        }

        if (!await _context.GameStatuses.AnyAsync(s => s.UserId == userId))
        {
            _context.GameStatuses.AddRange(statuses);
        }

        if (!await _context.GamePlayWiths.AnyAsync(pw => pw.UserId == userId))
        {
            _context.GamePlayWiths.AddRange(playWiths);
        }

        if (!await _context.GamePlayedStatuses.AnyAsync(ps => ps.UserId == userId))
        {
            _context.GamePlayedStatuses.AddRange(playedStatuses);
        }

        if (!await _context.GameReplayTypes.AnyAsync(rt => rt.UserId == userId))
        {
            _context.GameReplayTypes.AddRange(
                new GameReplayType { Name = ReplayLabel("Replay", "Rejugado"), Color = "#61afef", SortOrder = 1, IsDefault = true, ReplayType = SpecialReplayType.Replay, UserId = userId },
                new GameReplayType { Name = "DLC", Color = "#c678dd", SortOrder = 2, UserId = userId },
                new GameReplayType { Name = ReplayLabel("Expansion", "Expansión"), Color = "#98c379", SortOrder = 3, UserId = userId },
                new GameReplayType { Name = "NG+", Color = "#e5c07b", SortOrder = 4, UserId = userId },
                new GameReplayType { Name = "100%", Color = "#e06c75", SortOrder = 5, UserId = userId },
                new GameReplayType { Name = ReplayLabel("Achievements", "Logros"), Color = "#56b6c2", SortOrder = 6, UserId = userId }
            );
        }

        await _context.SaveChangesAsync();
    }
}
