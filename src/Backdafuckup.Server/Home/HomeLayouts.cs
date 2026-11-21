using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Home;

/// <summary>
/// The home screen layout of each user: their own (<c>user_preferences</c>, key <see cref="PreferenceKey"/>), else the
/// default for everyone an administrator saved (<c>settings</c>, key <see cref="DefaultSettingKey"/>), else the built-in one.
/// </summary>
public sealed class HomeLayouts(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public const string PreferenceKey = "home";

    public const string DefaultSettingKey = "home.layout";

    /// <summary>Overview, comfortable, the default cards shown and the others hidden, in the default order.</summary>
    public static HomeLayoutDto BuiltIn { get; } = new(
        HomeStyles.Overview, HomeDensities.Comfortable, [.. HomeCards.All.Select(id => new HomeCardDto(id, HomeCards.DefaultVisible.Contains(id)))]);

    /// <summary>The problem with a layout sent to be saved, or null when it is fine.</summary>
    public static string? Validate(HomeLayoutDto? layout) =>
        layout is null ? "A layout is needed."
        : !HomeStyles.All.Contains(layout.Style) ? $"There is no layout style \"{layout.Style}\" (known: {string.Join(", ", HomeStyles.All)})."
        : !HomeDensities.All.Contains(layout.Density) ? $"There is no density \"{layout.Density}\" (known: {string.Join(", ", HomeDensities.All)})."
        : null;

    /// <summary>Cards this server does not know are dropped, cards the layout does not name are appended hidden.</summary>
    public static HomeLayoutDto Normalize(HomeLayoutDto? layout)
    {
        if (layout is null)
        {
            return BuiltIn;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cards = new List<HomeCardDto>();
        foreach (var card in layout.Cards ?? [])
        {
            if (card is not null && HomeCards.All.Contains(card.Id) && seen.Add(card.Id))
            {
                cards.Add(card);
            }
        }

        cards.AddRange(HomeCards.All.Where(seen.Add).Select(id => new HomeCardDto(id, false)));
        return new HomeLayoutDto(
            HomeStyles.All.Contains(layout.Style) ? layout.Style : HomeStyles.Overview,
            HomeDensities.All.Contains(layout.Density) ? layout.Density : HomeDensities.Comfortable,
            cards);
    }

    public async Task<HomeLayoutStateDto> GetAsync(Guid userId, bool isAdministrator, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var mine = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId && p.Key == PreferenceKey, cancellationToken).ConfigureAwait(false);
        if (mine is not null && Read(mine.Value) is { } own)
        {
            return new HomeLayoutStateDto(Normalize(own), true, isAdministrator);
        }

        return new HomeLayoutStateDto(await DefaultAsync(db, cancellationToken).ConfigureAwait(false), false, isAdministrator);
    }

    public async Task<HomeLayoutStateDto> SaveAsync(Guid userId, bool isAdministrator, HomeLayoutDto layout, CancellationToken cancellationToken)
    {
        var normalized = Normalize(layout);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Key == PreferenceKey, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new UserPreferenceEntity { UserId = userId, Key = PreferenceKey, Value = string.Empty };
            db.UserPreferences.Add(row);
        }

        row.Value = JsonSerializer.Serialize(normalized, JsonSerializerOptions.Web);
        row.UpdatedUtc = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new HomeLayoutStateDto(normalized, true, isAdministrator);
    }

    /// <summary>Forgets the user's own layout: the default for everyone applies again.</summary>
    public async Task<HomeLayoutStateDto> ResetAsync(Guid userId, bool isAdministrator, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.UserPreferences.Where(p => p.UserId == userId && p.Key == PreferenceKey).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return new HomeLayoutStateDto(await DefaultAsync(db, cancellationToken).ConfigureAwait(false), false, isAdministrator);
    }

    /// <summary>Saves the default for everyone who has no layout of their own (administrators only; checked by the caller).</summary>
    public async Task<HomeLayoutDto> SaveDefaultAsync(HomeLayoutDto layout, CancellationToken cancellationToken)
    {
        var normalized = Normalize(layout);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == DefaultSettingKey, cancellationToken).ConfigureAwait(false);
        var value = JsonSerializer.Serialize(normalized, JsonSerializerOptions.Web);
        if (row is null)
        {
            db.Settings.Add(new AppSetting { Key = DefaultSettingKey, Value = value });
        }
        else
        {
            row.Value = value;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return normalized;
    }

    private static async Task<HomeLayoutDto> DefaultAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == DefaultSettingKey, cancellationToken).ConfigureAwait(false);
        return Normalize(row is null ? null : Read(row.Value));
    }

    private static HomeLayoutDto? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<HomeLayoutDto>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
