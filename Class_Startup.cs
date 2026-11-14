using System;
using System.Windows.Forms;

internal static class Class_Startup
{

    [STAThread]
    private static void Main(string[] args)
    {
        //FlashToolTest.exe --selftest <stock.rwd.gz> <stock.bin> <custom.rwd> <custom.bin> <log file>
        //runs the flash engine self test against a simulated ECU (no adapter used) and exits with the failures count
        if (args.Length == 6 && args[0] == "--selftest")
        {
            int Failures = Class_FlashSelfTest.RunAll(Application.StartupPath, args[1], args[2], args[3], args[4], args[5]);
            Environment.Exit(Failures);
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new GForm_Main());
    }
}
