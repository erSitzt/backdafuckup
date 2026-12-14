using System.Globalization;
using Backdafuckup.Contracts;
using Microsoft.AspNetCore.SignalR.Client;

namespace Backdafuckup.Web.Services;

/// <summary>Login state of the console. The layout shows setup or login until a user is signed in.</summary>
public sealed class AuthState
{
    private readonly ApiClient _api;

    public AuthState(ApiClient api)
    {
        _api = api;
        _api.Unauthorized += () =>
        {
            if (User is not null)
            {
                User = null;
                Changed?.Invoke();
            }
        };
    }

    public event Action? Changed;

    public bool Initialized { get; private set; }

    public bool SetupRequired { get; private set; }

    public CurrentUserDto? User { get; private set; }

    /// <summary>The signed-in user's role (<see cref="UserRoles"/>), or null.</summary>
    public string? Role => User is null ? null : UserRoles.Highest(User.Roles);

    /// <summary>Whether the user's role is <paramref name="minimum"/> or above.</summary>
    public bool Can(string minimum) => UserRoles.Rank(Role) >= UserRoles.Rank(minimum);

    /// <summary>Whether the user has the role on an object group (SQL publisher); the server checks the object.</summary>
    public bool HasScoped(string role) => User?.ScopedRoles?.Contains(role) == true;

    /// <summary>Roles on object groups only, no global role: the console shows the pages of the groups' objects (the server allows no more).</summary>
    public bool ScopedOnly => User is not null && Role is null && User.ScopedRoles is { Count: > 0 };

    /// <summary>A SQL publisher without a global role and no other role on groups: the console shows the SQL area only.</summary>
    public bool SqlOnly => ScopedOnly && User!.ScopedRoles!.All(r => r == UserRoles.SqlPublisher);

    /// <summary>The VMs and computers the user's roles on object groups reach, with the highest role on each (spec 2026-11-23-1344, F5).</summary>
    public IReadOnlyDictionary<string, string> Scope { get; private set; } = new Dictionary<string, string>();

    /// <summary>Whether some role on an object group (Read-only, Restore operator, Operator) is at least <paramref name="minimum"/>; the server checks the objects.</summary>
    public bool HasScopedAtLeast(string minimum) => User?.ScopedRoles?.Any(r => UserRoles.Rank(r) >= UserRoles.Rank(minimum)) == true;

    /// <summary>The global role, or a role on a group that holds the VM or computer, is at least <paramref name="minimum"/>.</summary>
    public bool CanOn(string minimum, string? nativeId) =>
        Can(minimum) || (nativeId is not null && Scope.TryGetValue(nativeId, out var role) && UserRoles.Rank(role) >= UserRoles.Rank(minimum));

    /// <summary><see cref="CanOn"/> for every object (and at least one, unless the global role allows it anyway).</summary>
    public bool CanOnAll(string minimum, IEnumerable<string> nativeIds)
    {
        if (Can(minimum))
        {
            return true;
        }

        var ids = nativeIds.ToList();
        return ids.Count > 0 && ids.All(id => CanOn(minimum, id));
    }

    /// <summary>The role for the top bar: the global one, else the roles on groups.</summary>
    public string RoleText => Role is not null ? UserRoles.Display(Role)
        : User?.ScopedRoles is { Count: > 0 } scoped ? string.Join(", ", scoped.Select(UserRoles.Display))
        : UserRoles.Display(null);

    /// <summary>The global role, or the scoped one on some group.</summary>
    public bool Can(string minimum, string? orScoped) => Can(minimum) || (orScoped is not null && HasScoped(orScoped));

    /// <summary>Sets the signed-in user without asking the server (component tests).</summary>
    internal void Use(CurrentUserDto? user, IReadOnlyDictionary<string, string>? scope = null)
    {
        User = user;
        Scope = scope ?? new Dictionary<string, string>();
        Initialized = true;
        Changed?.Invoke();
    }

    public async Task InitializeAsync()
    {
        SetupRequired = (await _api.GetAsync<SetupStatusDto>("api/setup/status")).SetupRequired;
        User = null;
        if (!SetupRequired)
        {
            try
            {
                User = await _api.GetAsync<CurrentUserDto>("api/auth/me");
                Scope = User.ScopedRoles?.Any(r => UserRoles.Rank(r) >= 0) == true
                    ? (await _api.GetAsync<UserScopeDto>("api/auth/scope")).Objects
                    : new Dictionary<string, string>();
            }
            catch (ApiException)
            {
                User = null;
            }
        }

        Initialized = true;
        Changed?.Invoke();
    }

    public async Task LoginAsync(string userName, string password)
    {
        await _api.PostAsync("api/auth/login", new LoginRequestDto(userName, password));
        await InitializeAsync();
    }

    public async Task LogoutAsync()
    {
        await _api.PostAsync("api/auth/logout");
        User = null;
        Changed?.Invoke();
    }
}

/// <summary>SignalR connection for live session progress and logs.</summary>
public sealed class LiveConnection(Microsoft.AspNetCore.Components.NavigationManager navigation) : IAsyncDisposable
{
    private HubConnection? _hub;

    public event Action<SessionSummaryDto>? SessionUpdated;

    public event Action<SessionTaskDto>? TaskUpdated;

    public event Action<LogEntryDto>? LogEntryUpserted;

    /// <summary>A running session's data path (every 30 s at most, only for sessions this connection joined).</summary>
    public event Action<Guid, DataPathDto>? DataPathUpdated;

    public async Task EnsureStartedAsync()
    {
        if (_hub is not null)
        {
            return;
        }

        _hub = new HubConnectionBuilder().WithUrl(navigation.ToAbsoluteUri("hubs/live")).WithAutomaticReconnect().Build();
        _hub.On<SessionSummaryDto>(nameof(ILiveClient.SessionUpdated), s => SessionUpdated?.Invoke(s));
        _hub.On<SessionTaskDto>(nameof(ILiveClient.TaskUpdated), t => TaskUpdated?.Invoke(t));
        _hub.On<LogEntryDto>(nameof(ILiveClient.LogEntryUpserted), e => LogEntryUpserted?.Invoke(e));
        _hub.On<Guid, DataPathDto>(nameof(ILiveClient.DataPathUpdated), (id, path) => DataPathUpdated?.Invoke(id, path));
        await _hub.StartAsync();
    }

    public async Task JoinSessionAsync(Guid sessionId)
    {
        await EnsureStartedAsync();
        await _hub!.InvokeAsync("JoinSession", sessionId);
    }

    public async Task LeaveSessionAsync(Guid sessionId)
    {
        if (_hub is { State: HubConnectionState.Connected })
        {
            await _hub.InvokeAsync("LeaveSession", sessionId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }
    }
}

public static class Fmt
{
    public static string Bytes(long? bytes)
    {
        if (bytes is not { } b)
        {
            return "–";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = b;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    /// <summary>
    /// A VM's power state in one wording for every platform (XAPI: Running/Halted/Suspended/Paused; vSphere:
    /// poweredOn/poweredOff/suspended; Hyper-V: running/off/saved/paused).
    /// </summary>
    public static string Power(string? state) => state switch
    {
        "Running" or "poweredOn" or "running" => "Running",
        "Halted" or "poweredOff" or "off" => "Off",
        "Suspended" or "suspended" or "saved" => "Suspended",
        "Paused" or "paused" => "Paused",
        null or "" => "–",
        var other => other,
    };

    public static string Rate(double? bytesPerSecond) => bytesPerSecond is > 0 and var rate ? Bytes((long)rate) + "/s" : "–";

    public static string Ratio(double? ratio) => ratio switch
    {
        null => "–",
        double.PositiveInfinity => "∞",
        { } r => r.ToString("0.0", CultureInfo.CurrentCulture) + "x",
    };

    public static string Percent(double share) => (share * 100).ToString("0", CultureInfo.CurrentCulture) + " %";

    public static string Seconds(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    public static string Time(DateTimeOffset? value) => value?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "–";

    public static string Duration(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start is null)
        {
            return "–";
        }

        var span = (end ?? DateTimeOffset.UtcNow) - start.Value;
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    /// <summary>A length of time in words: "40 s", "12 min", "3 h 5 min", "2 d 4 h".</summary>
    public static string Span(TimeSpan span) =>
        span.TotalMinutes < 1 ? $"{Math.Max(0, (int)span.TotalSeconds)} s"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours} h {span.Minutes} min"
        : $"{(int)span.TotalDays} d {span.Hours} h";

    /// <summary>The icon of a state (see <see cref="StateColor"/>).</summary>
    public static string StateIcon(string? state) => state switch
    {
        "Succeeded" or "Success" or "Available" or "Online" or "Connected" => MudBlazor.Icons.Material.Filled.CheckCircle,
        "Warning" => MudBlazor.Icons.Material.Filled.Warning,
        "Failed" or "Error" or "Offline" => MudBlazor.Icons.Material.Filled.Error,
        "Running" or "Stopping" => MudBlazor.Icons.Material.Filled.Sync,
        "Queued" => MudBlazor.Icons.Material.Filled.Schedule,
        _ => MudBlazor.Icons.Material.Filled.Circle,
    };

    /// <summary>A session kind as people say it ("SqlRestore" → "SQL restore").</summary>
    public static string Kind(string? kind) => kind switch
    {
        "Backup" => "Backup",
        "Restore" => "VM restore",
        "RepositoryMaintenance" => "Maintenance",
        "RepositoryMove" => "Move between extents",
        "InstantRecovery" => "Instant recovery",
        "AgentDeployment" => "Agent installation",
        "FileBrowse" => "File browser",
        "FileRestore" => "File restore",
        "SqlPublish" => "SQL publish",
        "SqlRestore" => "SQL restore",
        "SqlExport" => "SQL export",
        "SqlBackup" => "SQL Server backups",
        "AdExplore" => "AD explore",
        "AdRestore" => "AD restore",
        "TapeMaintenance" => "Tape library",
        "TapeBackup" => "Backup to tape",
        "TapeRestore" => "Restore from tape",
        "Copy" => "Backup copy",
        null => string.Empty,
        _ => kind,
    };

    /// <summary>A session kind with what it works on: a namespace's backup or restore is not a VM's.</summary>
    public static string Kind(string? kind, string? objectKind) => (kind, objectKind) switch
    {
        ("Backup", Contracts.RestorePointObjectKinds.KubernetesNamespace) => "Namespace backup",
        ("Restore", Contracts.RestorePointObjectKinds.KubernetesNamespace) => "Namespace restore",
        _ => Kind(kind),
    };

    public static MudBlazor.Color StateColor(string? state) => state switch
    {
        "Succeeded" or "Success" or "Available" or "Online" or "Connected" => MudBlazor.Color.Success,
        "Warning" => MudBlazor.Color.Warning,
        "Failed" or "Error" or "Offline" => MudBlazor.Color.Error,
        "Running" or "Stopping" or "Queued" => MudBlazor.Color.Info,
        _ => MudBlazor.Color.Default,
    };
}
