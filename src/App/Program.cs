using System.Runtime.CompilerServices;

namespace QuickPreview;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--preview-worker-contained")
        {
            // Do not touch the selected file until the parent has installed the
            // CPU/memory/kill-on-close job. Parent failure closes the pipe (EOF).
            if (Console.ReadLine() != "QuickPreview-job-ready") return 2;
            return PreviewWorker.Run(args.Skip(1).ToArray());
        }

        // A disposable decoder does not need a WPF Application, XAML resources,
        // window styles or a UI dispatcher before it can read a single image.
        if (args.FirstOrDefault() == "--preview-worker")
            return PreviewWorker.Run(args.Skip(1).ToArray());

        return RunUi();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunUi()
    {
        var application = new App();
        application.InitializeComponent();
        return application.Run();
    }
}
