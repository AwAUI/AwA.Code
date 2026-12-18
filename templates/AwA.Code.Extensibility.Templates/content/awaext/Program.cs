using AwA.Code.Extensibility;

return await AwaExtensionHost.RunAsync<AwaExtTemplate.Extension>(args);

namespace AwaExtTemplate
{
    /// <summary>
    /// Entry point of the extension. AwA.Code starts this executable on the native extension host the first time
    /// one of its activation events fires (here: running a contributed command) and calls <see cref="ActivateAsync"/>.
    /// </summary>
    public sealed class Extension : IAwaExtension
    {
        public Task ActivateAsync(ExtensionContext context, CancellationToken cancellation)
        {
            var output = context.Window.CreateOutputChannel("AwaExtension Display Name");
            context.Subscriptions.Add(output);
            output.AppendLine($"Activated by '{context.ActivationReason}'.");

            context.Subscriptions.Add(context.Commands.Register("awa-extension-name.helloWorld", async ct =>
            {
                await context.Window.ShowInformationMessageAsync("Hello World from AwaExtension Display Name!");
                output.AppendLine("helloWorld executed.");
            }));

            return Task.CompletedTask;
        }
    }
}
