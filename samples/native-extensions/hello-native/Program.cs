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

            return Task.CompletedTask;
        }
    }
}
