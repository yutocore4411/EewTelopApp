using EewTelopApp.Core;

namespace EewTelopApp
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // 例外で黙って落ちたり、原因が分からなくならないようにログへ残す
            Application.ThreadException += (_, e) => AppLog.Write("UIスレッドの例外", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("未処理の例外", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                AppLog.Write("Taskの未観測例外", e.Exception);
                e.SetObserved();
            };

            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            Application.Run(new Form1());
        }
    }
}
