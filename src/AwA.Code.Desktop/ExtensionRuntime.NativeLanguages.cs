using AwA.Code.Core;
using AwA.Code.Core.Editing;

namespace AwA.Code.Desktop;

/// <summary>
/// Language features and diagnostics contributed by native extension hosts. Every native host has its own provider
/// handle space and diagnostic owners (namespaced as <c>publisher.name/owner</c>); queries fan out over the Node host
/// and all native hosts (see <see cref="TryGetLanguageFeatureContext"/>).
/// </summary>
internal sealed partial class ExtensionRuntime
{
    private void AttachNativeLanguageAndDiagnosticsBridge(HostSession session)
    {
        lock (langDiagLock)
            nativeLangDiag[session] = new NativeLangDiagState(session);

        var client = session.Client;
        client.DiagnosticsChanged += batch => OnNativeDiagnosticsChanged(session, batch);
        client.DiagnosticsCleared += owner => OnNativeDiagnosticsCleared(session, owner);
        client.LanguageFeatureRegistered += reg => OnNativeLanguageFeatureRegistered(session, reg);
        client.LanguageFeatureUnregistered += handle => OnNativeLanguageFeatureUnregistered(session, handle);
        client.LanguageFeatureEventEmitted += (_, _) => OnNativeLanguageFeatureEvent(session);
    }

    /// <summary>Drops everything a stopped/crashed native host contributed and tells the workbench.</summary>
    private void ResetNativeLanguageAndDiagnostics(HostSession session)
    {
        // Language servers belong to the extension, not the generation: keep them when a newer host already took over.
        if (session.NativeExtensionId is { } extensionId)
        {
            bool superseded;
            lock (nativeHostsLock)
                superseded = nativeHosts.TryGetValue(extensionId, out var current) && !ReferenceEquals(current, session);
            if (!superseded)
                owner.RemoveExtensionLanguageServers(extensionId);
        }

        string[] owners;
        bool hadFeatures;
        lock (langDiagLock)
        {
            if (!nativeLangDiag.Remove(session, out var state))
                return;
            owners = [.. state.Diagnostics.Keys];
            hadFeatures = state.Features.Count > 0;
            if (hadFeatures)
                languageFeaturesRevisionCounter++;
        }

        NotifyClearedDiagnosticOwners(owners);
        if (hadFeatures)
            PublishLanguageFeaturesRevisionOnUi();
    }

    private static string NativeDiagnosticOwner(HostSession session, string owner) =>
        $"{session.NativeExtensionId}/{owner}";

    private bool TryGetNativeState(HostSession session, out NativeLangDiagState state)
    {
        if (disposed || session.Stopping)
        {
            state = null!;
            return false;
        }
        return nativeLangDiag.TryGetValue(session, out state!);
    }

    private void OnNativeDiagnosticsChanged(HostSession session, ExtensionDiagnosticsBatch batch)
    {
        if (string.IsNullOrEmpty(batch.Owner))
            return;

        var owner = NativeDiagnosticOwner(session, batch.Owner);
        List<(Uri CanonicalUri, IReadOnlyList<ExtensionDiagnosticMarker> Markers)> updates = [with(capacity: batch.Entries.Count)];
        lock (langDiagLock)
        {
            if (!TryGetNativeState(session, out var state))
                return;

            if (!state.Diagnostics.TryGetValue(owner, out var byUri))
            {
                byUri = new Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>(CanonicalUriEqualityComparer.Instance);
                state.Diagnostics[owner] = byUri;
            }

            foreach (var entry in batch.Entries)
            {
                var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(entry.Uri);
                if (entry.Markers.Count == 0)
                    byUri.Remove(canonical);
                else
                    byUri[canonical] = entry.Markers;
                updates.Add((canonical, entry.Markers));
            }

            if (byUri.Count == 0)
                state.Diagnostics.Remove(owner);
        }

        var handler = ExtensionDiagnosticsUpdated;
        if (handler is null)
            return;
        foreach (var (uri, markers) in updates)
        {
            try
            {
                handler(owner, uri, markers);
            }
            catch
            {
                // Protect the host event pump from subscriber exceptions.
            }
        }
    }

    private void OnNativeDiagnosticsCleared(HostSession session, string owner)
    {
        if (string.IsNullOrEmpty(owner))
            return;

        var namespaced = NativeDiagnosticOwner(session, owner);
        lock (langDiagLock)
        {
            if (!TryGetNativeState(session, out var state))
                return;
            state.Diagnostics.Remove(namespaced);
        }
        NotifyClearedDiagnosticOwners([namespaced]);
    }

    private void OnNativeLanguageFeatureRegistered(HostSession session, ExtensionLanguageFeatureRegistration registration)
    {
        lock (langDiagLock)
        {
            if (!TryGetNativeState(session, out var state))
                return;
            state.Features[registration.Handle] = registration;
            languageFeaturesRevisionCounter++;
        }

        // Selector hosts must see every document their providers can be asked about.
        if (session.DocumentSync == "selector" && registration.Selectors.Count > 0)
        {
            lock (session.StateLock)
                session.DocumentSelectors.AddRange(registration.Selectors);
            NotifyWorkbenchLayoutChanged(session);
        }

        PublishLanguageFeaturesRevisionOnUi();
    }

    private void OnNativeLanguageFeatureUnregistered(HostSession session, int handle)
    {
        bool removed;
        lock (langDiagLock)
        {
            if (!TryGetNativeState(session, out var state))
                return;
            removed = state.Features.Remove(handle);
            if (removed)
                languageFeaturesRevisionCounter++;
        }
        if (removed)
            PublishLanguageFeaturesRevisionOnUi();
    }

    private void OnNativeLanguageFeatureEvent(HostSession session)
    {
        lock (langDiagLock)
        {
            if (!TryGetNativeState(session, out _))
                return;
            languageFeaturesRevisionCounter++;
        }
        PublishLanguageFeaturesRevisionOnUi();
    }
}
