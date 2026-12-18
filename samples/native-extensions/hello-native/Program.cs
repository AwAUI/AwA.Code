using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Extensibility;

return await AwaExtensionHost.RunAsync<HelloNative.HelloExtension>(args);

namespace HelloNative
{
    /// <summary>Sample native extension: commands, messages, QuickPick, InputBox, status bar, output channel and progress.</summary>
    public sealed class HelloExtension : IAwaExtension
    {
        private static readonly string[] Colors = ["Red", "Green", "Blue", "Purple"];

        private OutputChannel? output;
        private StatusBarItem? status;

        public Task ActivateAsync(ExtensionContext context, CancellationToken cancellation)
        {
            output = context.Window.CreateOutputChannel("Hello Native");
            context.Subscriptions.Add(output);
            output.AppendLine($"Activated by '{context.ActivationReason}' in {context.ExtensionPath} (pid {Environment.ProcessId}).");

            status = context.Window.CreateStatusBarItem("hello", StatusBarAlignment.Right, priority: 100);
            status.Text = "$(zap) Native";
            status.Tooltip = "Hello Native (C#) — click to pick a color";
            status.Command = "helloNative.pickColor";
            status.Show();
            context.Subscriptions.Add(status);

            var window = context.Window;

            context.Subscriptions.Add(context.Commands.Register("helloNative.sayHello", async ct =>
            {
                var answer = await window.ShowInformationMessageAsync("Hello from a NativeAOT C# extension!", "Show Log", "Dismiss");
                output.AppendLine($"sayHello → {answer ?? "(dismissed)"}");
                if (answer == "Show Log")
                    await context.Commands.ExecuteAsync("workbench.action.output.toggleOutput", cancellation: ct);
            }));

            context.Subscriptions.Add(context.Commands.Register("helloNative.pickColor", async ct =>
            {
                var items = Colors.Select(c => new QuickPickItem(c) { Description = c == "Purple" ? "default" : null }).ToArray();
                var picked = await window.ShowQuickPickAsync(items, new QuickPickOptions { Title = "Hello Native", PlaceHolder = "Pick a color" }, ct);
                if (picked is null)
                    return;
                status.Text = $"$(zap) {picked.Label}";
                output.AppendLine($"pickColor → {picked.Label}");
            }));

            context.Subscriptions.Add(context.Commands.Register("helloNative.askName", async ct =>
            {
                var name = await window.ShowInputBoxAsync(new InputBoxOptions { Title = "Hello Native", Prompt = "What is your name?", PlaceHolder = "Ada" }, ct);
                if (!string.IsNullOrWhiteSpace(name))
                    await window.ShowInformationMessageAsync($"Nice to meet you, {name}!");
            }));

            context.Subscriptions.Add(context.Commands.Register("helloNative.runTask", async ct =>
            {
                await window.WithProgressAsync(new ProgressOptions("Hello Native: counting") { Cancellable = true }, async (progress, token) =>
                {
                    for (int i = 1; i <= 10; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        progress.Report(new ProgressStep($"step {i}/10", 10));
                        await Task.Delay(300, token);
                    }
                }, ct);
                output.AppendLine("runTask → done");
            }));

            // Deterministic command used by the end-to-end tests: echoes its arguments and the activation reason.
            context.Subscriptions.Add(context.Commands.Register("helloNative.echo", (args, ct) =>
            {
                var echoed = new JsonArray();
                for (int i = 0; i < args.Count; i++)
                    echoed.Add(JsonNode.Parse(args[i].GetRawText()));
                var result = new JsonObject
                {
                    ["args"] = echoed,
                    ["activationReason"] = context.ActivationReason,
                    ["extensionId"] = context.ExtensionId,
                };
                return Task.FromResult<JsonNode?>(result);
            }));

            // Documents: with documentSync "selector" AwA.Code mirrors markdown files (onLanguage:markdown)
            // plus every document this extension opens or shows itself.
            context.Subscriptions.Add(context.Commands.Register("helloNative.describeDocument", (_, _) =>
            {
                var editor = window.ActiveTextEditor;
                var documents = new JsonArray();
                foreach (var document in context.Workspace.TextDocuments)
                    documents.Add((JsonNode?)JsonValue.Create(document.Uri.ToString()));
                var result = new JsonObject
                {
                    ["uri"] = editor?.Document.Uri.ToString(),
                    ["languageId"] = editor?.Document.LanguageId,
                    ["lineCount"] = editor?.Document.LineCount,
                    ["version"] = editor?.Document.Version,
                    ["firstLine"] = editor is { Document.LineCount: > 0 } ? editor.Document.LineAt(0).Text : null,
                    ["selection"] = editor is null ? null : $"{editor.Selection.Active.Line}:{editor.Selection.Active.Character}",
                    ["documents"] = documents,
                };
                return Task.FromResult<JsonNode?>(result);
            }));

            context.Subscriptions.Add(context.Commands.Register("helloNative.insertHeader", async (_, ct) =>
            {
                if (window.ActiveTextEditor is not { } editor)
                {
                    await window.ShowWarningMessageAsync("Hello Native: no active editor.");
                    return (JsonNode?)JsonValue.Create(false);
                }
                var header = editor.Document.LanguageId == "markdown" ? "<!-- Hello from native C# -->" : "// Hello from native C#";
                bool applied = await editor.EditAsync(edit => edit.Insert(new Position(0, 0), header + "\n"), ct);
                output.AppendLine($"insertHeader({editor.Document.FileName}) → {applied}");
                return (JsonNode?)JsonValue.Create(applied);
            }));

            context.Subscriptions.Add(context.Commands.Register("helloNative.openFile", async (args, ct) =>
            {
                string? path = args.Count > 0 ? args[0].GetString() : await window.ShowInputBoxAsync(new InputBoxOptions { Prompt = "File path" }, ct);
                if (string.IsNullOrWhiteSpace(path))
                    return null;
                var document = await context.Workspace.OpenTextDocumentAsync(path, ct);
                var editor = await window.ShowTextDocumentAsync(document, new ShowTextDocumentOptions { Selection = new TextRange(0, 0, 0, 0) }, ct);
                return new JsonObject
                {
                    ["editorId"] = editor?.Id,
                    ["languageId"] = document.LanguageId,
                    ["lineCount"] = document.LineCount,
                };
            }));

            // Language features for markdown: word-count CodeLens per heading, heading hover, TODO diagnostics.
            DocumentFilter[] markdown = [DocumentFilter.ForLanguage("markdown")];
            context.Subscriptions.Add(context.Languages.RegisterCodeLensProvider(markdown, (document, _) =>
            {
                var lenses = new List<CodeLens>();
                for (int i = 0; i < document.LineCount; i++)
                {
                    var line = document.LineAt(i);
                    if (!line.Text.StartsWith('#'))
                        continue;
                    var heading = line.Text.TrimStart('#', ' ');
                    lenses.Add(new CodeLens(line.Range, new Command(
                        "helloNative.echo",
                        $"$(zap) {CountWords(document, i)} words",
                        [JsonValue.Create(heading)])));
                }
                return Task.FromResult<IReadOnlyList<CodeLens>>(lenses);
            }));

            context.Subscriptions.Add(context.Languages.RegisterHoverProvider(markdown, (document, position, _) =>
            {
                var line = document.LineAt(position.Line);
                int level = line.Text.TakeWhile(static c => c == '#').Count();
                return Task.FromResult<Hover?>(level is > 0 and <= 6
                    ? new Hover($"**Hello Native**: heading level {level}", line.Range)
                    : null);
            }));

            var todos = context.Languages.CreateDiagnosticCollection("hello-native");
            context.Subscriptions.Add(todos);
            void Lint(TextDocument document)
            {
                if (document.LanguageId != "markdown")
                    return;
                var found = new List<Diagnostic>();
                for (int i = 0; i < document.LineCount; i++)
                {
                    int at = document.LineAt(i).Text.IndexOf("TODO", StringComparison.Ordinal);
                    if (at >= 0)
                        found.Add(new Diagnostic(new TextRange(i, at, i, at + 4), "TODO left in document", DiagnosticSeverity.Warning)
                        {
                            Code = "todo",
                            Source = "hello-native",
                        });
                }
                todos.Set(document.Uri, found);
            }
            foreach (var document in context.Workspace.TextDocuments)
                Lint(document);
            context.Workspace.DidOpenTextDocument += Lint;
            context.Workspace.DidChangeTextDocument += e => Lint(e.Document);
            context.Workspace.DidCloseTextDocument += document => todos.Delete(document.Uri);

            // Tree view in the Explorer (contributes.views + onView activation) with a refresh title action.
            var colorsView = window.CreateTreeView("helloNative.colors", new ColorTree(), new TreeViewOptions { ShowCollapseAll = true });
            colorsView.Description = $"{Colors.Length} colors";
            context.Subscriptions.Add(colorsView);
            context.Subscriptions.Add(context.Commands.Register("helloNative.refreshColors", _ =>
            {
                colorsView.Refresh();
                return Task.CompletedTask;
            }));

            // Imperative quick pick: results are recomputed asynchronously while the user types.
            context.Subscriptions.Add(context.Commands.Register("helloNative.searchColors", async (_, ct) =>
            {
                var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var quickPick = window.CreateQuickPick();
                quickPick.Title = "Hello Native: search colors";
                quickPick.Placeholder = "Type to filter shades";
                quickPick.Items = Shades("");
                int query = 0;
                quickPick.DidChangeValue += async value =>
                {
                    int mine = ++query;
                    quickPick.Busy = true;
                    try
                    {
                        await Task.Delay(20, ct); // Stands in for a real asynchronous search.
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    if (mine != query)
                        return; // A newer keystroke owns the result.
                    quickPick.Items = Shades(value);
                    quickPick.Busy = false;
                };
                quickPick.DidAccept += () =>
                {
                    var chosen = quickPick.SelectedItems.FirstOrDefault() ?? quickPick.ActiveItems.FirstOrDefault();
                    result.TrySetResult(chosen?.Label);
                    quickPick.Hide();
                };
                quickPick.DidHide += () => result.TrySetResult(null);
                using var cancel = ct.Register(() => result.TrySetResult(null));
                quickPick.Show();

                var label = await result.Task;
                output.AppendLine($"searchColors → {label ?? "(cancelled)"}");
                return (JsonNode?)JsonValue.Create(label);
            }));

            // Terminal: one shared "Hello Native" terminal.
            Terminal? terminal = null;
            context.Subscriptions.Add(context.Commands.Register("helloNative.openTerminal", _ =>
            {
                terminal ??= window.CreateTerminal(new TerminalOptions("Hello Native") { Cwd = context.Workspace.Folders.FirstOrDefault()?.Uri.LocalPath });
                terminal.Show();
                terminal.SendText("echo hello from a native C# extension");
                return Task.CompletedTask;
            }));
            context.Subscriptions.Add(context.Commands.Register("helloNative.closeTerminal", _ =>
            {
                terminal?.Dispose();
                terminal = null;
                return Task.CompletedTask;
            }));

            // globalState survives restarts: a run counter.
            context.Subscriptions.Add(context.Commands.Register("helloNative.countRuns", async (_, _) =>
            {
                int runs = (int)context.GlobalState.GetNumber("runs") + 1;
                await context.GlobalState.UpdateAsync("runs", JsonValue.Create(runs));
                return (JsonNode?)JsonValue.Create(runs);
            }));

            // Language server: registers a stdio server (declared in contributes.awacode.languageServers) with AwA.Code's
            // LSP client. Arguments: [id, absolute command, ...args]; returns { registered, error }.
            IDisposable? languageServer = null;
            context.Subscriptions.Add(new Disposable(() =>
            {
                languageServer?.Dispose();
                languageServer = null;
            }));
            static string ReadStringArg(JsonElement element, string fallback = "") =>
                element.ValueKind == JsonValueKind.String ? element.GetString() ?? fallback : fallback;
            context.Subscriptions.Add(context.Commands.Register("helloNative.registerLanguageServer", async (args, ct) =>
            {
                string id = args.Count > 0 ? ReadStringArg(args[0], "hello-lsp") : "hello-lsp";
                string command = args.Count > 1 ? ReadStringArg(args[1]) : "";
                var serverArgs = new List<string>();
                for (int i = 2; i < args.Count; i++)
                    serverArgs.Add(ReadStringArg(args[i]));
                try
                {
                    languageServer?.Dispose();
                    languageServer = await context.Languages.RegisterLanguageServerAsync(
                        new LanguageServerOptions(id, ["markdown"], command) { Args = serverArgs }, ct);
                    return (JsonNode?)new JsonObject { ["registered"] = true };
                }
                catch (ExtensionProtocolException ex)
                {
                    languageServer = null;
                    return new JsonObject { ["registered"] = false, ["error"] = ex.Message };
                }
            }));
            context.Subscriptions.Add(context.Commands.Register("helloNative.unregisterLanguageServer", _ =>
            {
                languageServer?.Dispose();
                languageServer = null;
                return Task.CompletedTask;
            }));

            // Advertises the "hello-native" debug type (contributes.debuggers) to the workbench.
            context.Subscriptions.Add(context.Debug.RegisterDebugConfigurationProvider("hello-native", new DemoDebugProvider()));

            window.DidChangeActiveTextEditor += editor =>
                output.AppendLine($"active editor → {editor?.Document.FileName ?? "(none)"}");

            return Task.CompletedTask;
        }

        private static QuickPickItem[] Shades(string filter) =>
            [.. Colors
                .SelectMany(static c => new[] { $"Light {c}", $"Dark {c}" })
                .Where(s => s.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Select(static s => new QuickPickItem(s))];

        private sealed class DemoDebugProvider : DebugConfigurationProvider
        {
            public override Task<IReadOnlyList<JsonObject>> ProvideDebugConfigurationsAsync(WorkspaceFolder? folder, CancellationToken cancellation) =>
                Task.FromResult<IReadOnlyList<JsonObject>>(
                [
                    new JsonObject { ["type"] = "hello-native", ["request"] = "launch", ["name"] = "Hello Native (demo)" },
                ]);
        }

        private sealed record ColorNode(string Color, string? Shade);

        /// <summary>Colors at the root, two shades below each; clicking a shade runs <c>helloNative.echo</c>.</summary>
        private sealed class ColorTree : TreeDataProvider<ColorNode>
        {
            public override Task<IReadOnlyList<ColorNode>> GetRootsAsync(CancellationToken cancellation) =>
                Task.FromResult<IReadOnlyList<ColorNode>>([.. Colors.Select(static c => new ColorNode(c, null))]);

            public override Task<IReadOnlyList<ColorNode>> GetChildrenAsync(ColorNode element, CancellationToken cancellation) =>
                Task.FromResult<IReadOnlyList<ColorNode>>(element.Shade is null
                    ? [new ColorNode(element.Color, "Light"), new ColorNode(element.Color, "Dark")]
                    : []);

            public override TreeItem GetTreeItem(ColorNode element) => element.Shade is null
                ? new TreeItem(element.Color)
                {
                    Id = element.Color,
                    IconId = "symbol-color",
                    ContextValue = "color",
                    CollapsibleState = TreeItemCollapsibleState.Collapsed,
                }
                : new TreeItem($"{element.Shade} {element.Color}")
                {
                    Id = $"{element.Color}/{element.Shade}",
                    IconId = "circle-filled",
                    ContextValue = "shade",
                    Command = new Command("helloNative.echo", "Echo shade", [JsonValue.Create($"{element.Shade} {element.Color}")]),
                };
        }

        /// <summary>Words between heading line <paramref name="heading"/> and the next heading.</summary>
        private static int CountWords(TextDocument document, int heading)
        {
            int words = 0;
            for (int i = heading + 1; i < document.LineCount; i++)
            {
                var text = document.LineAt(i).Text;
                if (text.StartsWith('#'))
                    break;
                words += text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            }
            return words;
        }
    }
}
