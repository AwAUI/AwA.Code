using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Foundation;

namespace AwA.Code.Tests;

public sealed class WindowsJumpListTests
{
    [Fact]
    public void BuildSnapshot_IncludesRecentFoldersAndWorkspaces_SkipsFilesMissingPathsAndDuplicates()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new RecentWorkspaceEntry[]
        {
            new(@"C:\Repos\AwA.Code", "AwA.Code", @"C:\Repos", RecentEntryKind.Folder, now, IsPinned: true),
            new(@"C:\Repos\app.code-workspace", "app.code-workspace", @"C:\Repos", RecentEntryKind.WorkspaceFile, now.AddMinutes(-1)),
            new(@"C:\Repos\AwA.Code\Program.cs", "Program.cs", @"C:\Repos\AwA.Code", RecentEntryKind.File, now.AddMinutes(-2)),
            new(@"c:\repos\awa.code", "AwA.Code", @"c:\repos", RecentEntryKind.Folder, now.AddMinutes(-3)),
            new(@"C:\Repos\DeletedProject", "DeletedProject", @"C:\Repos", RecentEntryKind.Folder, now.AddMinutes(-4)),
            new(@"C:\My Projects\Vue App", "Vue App", @"C:\My Projects", RecentEntryKind.Folder, now.AddMinutes(-5)),
        };

        var snapshot = WindowsJumpListService.BuildSnapshot(
            entries,
            executablePath: @"C:\Users\dev\AppData\Local\Programs\AwA Code\AwA Code.exe",
            recentCategoryTitle: "Recent",
            newWindowTitle: "New Window",
            maxRecentItems: 10,
            pathExists: static (path, _) => !path.Contains("DeletedProject", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(WindowsJumpListService.AppUserModelId, snapshot.AppUserModelId);
        Assert.Equal("Recent", snapshot.RecentCategoryTitle);
        Assert.Equal(3, snapshot.RecentItems.Count);

        Assert.Equal("AwA.Code", snapshot.RecentItems[0].Title);
        Assert.Equal(@"C:\Repos\AwA.Code", snapshot.RecentItems[0].Description);
        Assert.Equal("\"C:\\Repos\\AwA.Code\"", snapshot.RecentItems[0].Arguments);

        Assert.Equal("app.code-workspace", snapshot.RecentItems[1].Title);
        Assert.Equal("\"C:\\Repos\\app.code-workspace\"", snapshot.RecentItems[1].Arguments);

        Assert.Equal("Vue App", snapshot.RecentItems[2].Title);
        Assert.Equal("\"C:\\My Projects\\Vue App\"", snapshot.RecentItems[2].Arguments);

        var newWindowTask = Assert.Single(snapshot.Tasks);
        Assert.Equal("New Window", newWindowTask.Title);
        Assert.Equal("--new-window", newWindowTask.Arguments);
    }

    [Fact]
    public void BuildSnapshot_RespectsMaxRecentLimit()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = Enumerable.Range(1, 15)
            .Select(i => new RecentWorkspaceEntry($@"C:\Work\Project{i}", $"Project{i}", @"C:\Work", RecentEntryKind.Folder, now.AddMinutes(-i)))
            .ToArray();

        var snapshot = WindowsJumpListService.BuildSnapshot(
            entries,
            executablePath: @"C:\Apps\AwA Code.exe",
            recentCategoryTitle: "最近",
            newWindowTitle: "新建窗口",
            maxRecentItems: 5);

        Assert.Equal(5, snapshot.RecentItems.Count);
        Assert.Equal("Project1", snapshot.RecentItems[0].Title);
        Assert.Equal("Project5", snapshot.RecentItems[4].Title);
        Assert.Equal("最近", snapshot.RecentCategoryTitle);
        Assert.Equal("新建窗口", Assert.Single(snapshot.Tasks).Title);
    }

    [Theory]
    [InlineData(@"C:\Repos\AwA.Code", "\"C:\\Repos\\AwA.Code\"")]
    [InlineData(@"C:\My Projects\App\", "\"C:\\My Projects\\App\\\\\"")]
    [InlineData(@"C:\", "\"C:\\\\\"")]
    [InlineData(@"C:\Dir\has ""quotes""\sub", "\"C:\\Dir\\has \\\"quotes\\\"\\sub\"")]
    [InlineData("", "\"\"")]
    public void QuoteWindowsCommandLineArgument_FollowsCommandLineToArgvWRules(string input, string expected)
    {
        Assert.Equal(expected, WindowsJumpListService.QuoteWindowsCommandLineArgument(input));
    }
}
