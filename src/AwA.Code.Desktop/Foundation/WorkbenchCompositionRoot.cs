using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop.Localization;

namespace AwA.Code.Desktop.Foundation;

/// <summary>
/// Explicit per-window dependency graph produced by <see cref="WorkbenchCompositionRoot"/>.
/// Holds scoped lifetimes and services without relying on global singletons or service locators.
/// </summary>
public sealed class WorkbenchComposition : IWindowFoundationContext
{
    internal WorkbenchComposition(
        ApplicationScope applicationScope,
        bool ownsApplicationScope,
        ProfileScope profileScope,
        WindowScope windowScope,
        UiDispatcherGate uiDispatcher,
        Documents documents,
        ILocalExtensionManager extensionManager,
        bool ownsExtensionManager,
        ExtensionTrustStore trustStore,
        string resolvedInitialPath,
        string? initialWorkspaceRoot,
        bool ownsEphemeralProfile)
    {
        ApplicationScope = applicationScope;
        OwnsApplicationScope = ownsApplicationScope;
        ProfileScope = profileScope;
        WindowScope = windowScope;
        UiDispatcher = uiDispatcher;
        Documents = documents;
        ExtensionManager = extensionManager;
        OwnsExtensionManager = ownsExtensionManager;
        TrustStore = trustStore;
        ResolvedInitialPath = resolvedInitialPath;
        InitialWorkspaceRoot = initialWorkspaceRoot;
        OwnsEphemeralProfile = ownsEphemeralProfile;
    }

    public ApplicationScope ApplicationScope { get; }
    public bool OwnsApplicationScope { get; }
    public ProfileScope ProfileScope { get; }
    public WindowScope WindowScope { get; }
    public WorkspaceScope? WorkspaceScope => WindowScope.Workspace;
    public WindowId WindowId => WindowScope.Id;
    public long WindowEpoch => WindowScope.WindowEpoch;
    public long WorkspaceEpoch => WindowScope.WorkspaceEpoch;
    public UiDispatcherGate UiDispatcher { get; }
    IUiDispatcherGate IWindowFoundationContext.UiDispatcher => UiDispatcher;
    public ObservedTaskRunner Tasks => WindowScope.Tasks;
    public IDiagnosticSink Diagnostics => WindowScope.Diagnostics;
    public ActivationCoordinator Activation => ApplicationScope.Activation;
    public Documents Documents { get; }
    public ILocalExtensionManager ExtensionManager { get; }
    public bool OwnsExtensionManager { get; }
    internal ExtensionTrustStore TrustStore { get; }
    public string ResolvedInitialPath { get; }
    public string? InitialWorkspaceRoot { get; }
    public bool OwnsEphemeralProfile { get; }
}

/// <summary>
/// Explicit composition root wiring ApplicationScope -> ProfileScope -> WorkspaceScope (leased) -> WindowScope
/// and per-window services for Desktop.
/// </summary>
public static class WorkbenchCompositionRoot
{
    public static ApplicationScope CreateApplicationScope(
        IDiagnosticSink? diagnostics = null,
        AwA.Code.Core.Foundation.ApplicationId? id = null,
        UiLocaleSnapshot? displayLocale = null,
        UiLocalizer? localizer = null) =>
        new(diagnostics, id, displayLocale, localizer);

    public static WorkbenchComposition ComposeWindow(WorkbenchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var resolvedInitialPath = options.StartEmptyWindow && string.IsNullOrWhiteSpace(options.InitialPath)
            ? string.Empty
            : Path.GetFullPath(options.InitialPath ?? Directory.GetCurrentDirectory());
        var initialWorkspaceRoot = string.IsNullOrWhiteSpace(resolvedInitialPath)
            ? null
            : ResolveWorkspaceRoot(resolvedInitialPath);

        var profileDir = !string.IsNullOrWhiteSpace(options.ProfileDirectory)
            ? Path.GetFullPath(options.ProfileDirectory)
            : options.ExtensionManager?.ProfileDirectory ?? WorkbenchOptions.DefaultApplicationProfileDirectory;

        var ownsApplicationScope = options.ApplicationScope is null;
        var applicationScope = options.ApplicationScope ?? CreateApplicationScope(options.Diagnostics,
            localizer: WorkbenchLocalization.Create(profileDir, options.DisplayLocaleOverride));
        var diagnostics = options.Diagnostics ?? applicationScope.Diagnostics;

        var profileScope = applicationScope.GetOrCreateProfile(profileDir, options.OwnsEphemeralProfile);
        var windowId = options.WindowId ?? WindowId.CreateNew();
        var workspaceLease = applicationScope.AcquireWorkspaceLease(initialWorkspaceRoot, windowId.Value);
        var windowScope = applicationScope.CreateWindowScope(profileScope, workspaceLease, windowId);

        if (options.CloseParticipants is { Count: > 0 } participants)
        {
            for (int i = 0; i < participants.Count; i++)
                windowScope.RegisterCloseParticipant(participants[i]);
        }

        var uiDispatcher = new UiDispatcherGate(windowScope.Id, windowScope.LifetimeToken, diagnostics);
        windowScope.RegisterStoppingCallback(uiDispatcher.Invalidate);

        var documents = new Documents(options.Files ?? new LocalTextFiles(applicationScope.Localizer));
        bool ownsManager = options.ExtensionManager is null;
        var manager = options.ExtensionManager ?? new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = profileScope.ProfileDirectory,
        });
        var trustStore = new ExtensionTrustStore(manager.ProfileDirectory);

        diagnostics.RecordEvent(
            DiagnosticCategories.Composition,
            "window.composed",
            DiagnosticSeverity.Info,
            windowScope.ScopeId,
            windowScope.WindowEpoch,
            anonymousTargetId: workspaceLease.Workspace.AnonymousWorkspaceId);

        return new WorkbenchComposition(
            applicationScope,
            ownsApplicationScope,
            profileScope,
            windowScope,
            uiDispatcher,
            documents,
            manager,
            ownsManager,
            trustStore,
            resolvedInitialPath,
            initialWorkspaceRoot,
            options.OwnsEphemeralProfile);
    }

    internal static string? ResolveWorkspaceRoot(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return null;
        if (Directory.Exists(fullPath))
            return Path.TrimEndingDirectorySeparator(fullPath);
        var parent = Path.GetDirectoryName(fullPath);
        return string.IsNullOrWhiteSpace(parent) ? null : Path.TrimEndingDirectorySeparator(parent);
    }
}
