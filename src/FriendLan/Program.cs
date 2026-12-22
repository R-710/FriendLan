namespace FriendLan;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var mutex = new Mutex(true, @"Local\FriendLan-Prototype", out bool first);
        if (!first) { MessageBox.Show("FriendLan уже запущен.", "FriendLan"); return; }
        using var form = new MainForm(args.Contains("--host", StringComparer.OrdinalIgnoreCase));
        Application.ThreadException += (_, e) => { form.RecordUnhandledException(e.Exception); MessageBox.Show(e.Exception.Message, "FriendLan — ошибка"); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) form.RecordUnhandledException(ex); };
        Application.Run(form);
    }
}
