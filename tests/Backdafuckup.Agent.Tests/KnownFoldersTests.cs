using Backdafuckup.Agent.Core.Machine;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>The known folders of every profile, wherever each one keeps them (spec 2026-12-08-1222-known-folders-and-onedrive).</summary>
[Trait("Category", "Unit")]
public sealed class KnownFoldersTests
{
    private readonly Registry _registry = new();
    private readonly HashSet<string> _existing = new(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_folder_moved_to_OneDrive_is_found_there_and_a_folder_kept_in_place_at_its_default()
    {
        var alice = _registry.Add(@"C:\Users\alice");
        alice.Values["Personal"] = @"C:\Users\alice\OneDrive - Contoso\Documents";
        alice.Values["Desktop"] = @"%USERPROFILE%\OneDrive - Contoso\Desktop";
        alice.OneDriveFolders.Add(@"C:\Users\alice\OneDrive - Contoso");
        _existing.UnionWith([@"C:\Users\alice\OneDrive - Contoso\Documents", @"C:\Users\alice\OneDrive - Contoso\Desktop", @"C:\Users\alice\Pictures"]);

        var result = Resolve("Desktop", "Documents", "Pictures", "Music");

        var profile = Assert.Single(result.Profiles);
        Assert.Equal("alice", profile.User);
        Assert.Null(profile.Note);
        Assert.Equal(
            [
                ("Desktop", @"C:\Users\alice\OneDrive - Contoso\Desktop", KnownFolderPlaces.OneDrive),
                ("Documents", @"C:\Users\alice\OneDrive - Contoso\Documents", KnownFolderPlaces.OneDrive),
                ("Pictures", @"C:\Users\alice\Pictures", KnownFolderPlaces.Local),
                ("Music", @"C:\Users\alice\Music", KnownFolderPlaces.Missing),
            ],
            profile.Folders.Select(f => (f.Name, f.Path, f.Place)));
        Assert.Equal([@"C:\Users\alice\OneDrive - Contoso\Desktop", @"C:\Users\alice\OneDrive - Contoso\Documents", @"C:\Users\alice\Pictures"], result.Folders);
    }

    [Fact]
    public void A_share_and_a_variable_that_stays_are_named_and_left_out()
    {
        var bob = _registry.Add(@"C:\Users\bob");
        bob.Values["Personal"] = @"\\files.corp.example\home\bob\Documents";
        bob.Values["Desktop"] = @"%HOMESHARE%\Desktop";
        _existing.Add(@"\\files.corp.example\home\bob\Documents");

        var result = Resolve("Desktop", "Documents");

        var folders = Assert.Single(result.Profiles).Folders;
        Assert.Equal((KnownFolderPlaces.Unresolved, @"%HOMESHARE%\Desktop cannot be expanded"), (folders[0].Place, folders[0].Note));
        Assert.Equal((KnownFolderPlaces.Share, @"\\files.corp.example\home\bob\Documents"), (folders[1].Place, folders[1].Path));
        Assert.Empty(result.Folders);
    }

    [Fact]
    public void A_profile_whose_settings_cannot_be_read_gets_its_default_folders_with_a_note()
    {
        var carol = _registry.Add(@"C:\Users\carol");
        _registry.Broken.Add(@"C:\Users\carol");
        _ = carol;
        _existing.Add(@"C:\Users\carol\Documents");

        var profile = Assert.Single(Resolve("Documents").Profiles);
        Assert.Equal("its settings cannot be read (the file is in use); the default folders are taken", profile.Note);
        Assert.Equal((@"C:\Users\carol\Documents", KnownFolderPlaces.Local), (profile.Folders[0].Path, profile.Folders[0].Place));
    }

    [Fact]
    public void Folders_are_backed_up_once_also_when_one_lies_inside_another_and_unknown_names_are_ignored()
    {
        var dave = _registry.Add(@"C:\Users\dave");
        dave.Values["Personal"] = @"D:\Data\dave";
        dave.Values["My Pictures"] = @"D:\Data\dave\Pictures\";
        dave.Values["{374DE290-123F-4565-9164-39C4925E467B}"] = "%SystemDrive%";
        _existing.UnionWith([@"D:\Data\dave", @"D:\Data\dave\Pictures", @"C:\"]);

        var result = Resolve("Documents", "Pictures", "Downloads", "Library");

        Assert.Equal(["Documents", "Pictures", "Downloads"], Assert.Single(result.Profiles).Folders.Select(f => f.Name));
        Assert.Equal([@"D:\Data\dave", @"C:\"], result.Folders);
        Assert.Equal([@"c:\users", @"D:\Data"], KnownFolders.Outermost([@"C:\Users\alice", @"c:\users\", @"D:\Data", @"D:\Data\x"]));
    }

    private KnownFolderResult Resolve(params string[] names) =>
        KnownFolders.Resolve(_registry, names, v => v.Replace("%SystemDrive%", "C:", StringComparison.OrdinalIgnoreCase), _existing.Contains);

    private sealed class Registry : IKnownFolderRegistry
    {
        private readonly List<(UserProfile Profile, ProfileShellFolders Shell)> _profiles = [];

        public HashSet<string> Broken { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ProfileShellFolders Add(string path)
        {
            var shell = new ProfileShellFolders();
            _profiles.Add((new UserProfile($"S-1-5-21-1-2-3-{1000 + _profiles.Count}", path), shell));
            return shell;
        }

        public IReadOnlyList<UserProfile> Profiles() => [.. _profiles.Select(p => p.Profile)];

        public ProfileShellFolders Read(UserProfile profile) => Broken.Contains(profile.Path)
            ? throw new IOException("the file is in use")
            : _profiles.Single(p => p.Profile == profile).Shell;
    }
}
