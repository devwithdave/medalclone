using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("MedalClone")]
[assembly: AssemblyDescription("Ultra-Lightweight Native Desktop & Gameplay Instant Replay Clipper")]
[assembly: AssemblyProduct("MedalClone")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace MedalClone
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\MedalClone_SingleInstance_Mutex", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("MedalClone is already running! Check your System Tray.", "MedalClone", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                try { NativeInterop.SetProcessDPIAware(); } catch { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                bool startTray = false;
                if (args != null)
                {
                    foreach (string a in args)
                    {
                        if (string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(a, "-tray", StringComparison.OrdinalIgnoreCase))
                        {
                            startTray = true;
                        }
                    }
                }

                Application.Run(new MainForm(startTray));
            }
        }
    }
}
