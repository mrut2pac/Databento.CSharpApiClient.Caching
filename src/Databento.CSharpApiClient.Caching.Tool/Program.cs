using System;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// The <c>databento-cache</c> command
    /// </summary>
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // Ctrl+C asks the command to stop and waits for it: a restore or compaction stopped by the process ending would leave its work half done
            using(CancellationTokenSource stop = new())
            {
                ConsoleCancelEventHandler onCancelKey = (_, cancelEvent) =>
                {
                    cancelEvent.Cancel = true;
                    stop.Cancel();
                };
                Console.CancelKeyPress += onCancelKey;
                try
                {
                    return await ToolApp.RunAsync(args, new ToolContext(), stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    Console.CancelKeyPress -= onCancelKey;
                }
            }
        }
    }
}
