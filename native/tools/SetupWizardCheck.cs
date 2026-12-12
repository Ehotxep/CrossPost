using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Drive the packaged Inno Setup wizard on the disposable Windows runner.
public static class SetupWizardCheck
{
    private delegate bool Visit(IntPtr control, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, Visit visit, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr control);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr control);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr control, uint msg, IntPtr size, StringBuilder text);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr control, uint msg, IntPtr w, IntPtr l);

    private static string Read(IntPtr control)
    {
        var text = new StringBuilder(1024);
        SendMessage(control, 0x000D, (IntPtr)text.Capacity, text); // WM_GETTEXT
        return text.ToString();
    }

    public static void Install(string marker, string chosen)
    {
        var limit = DateTime.UtcNow.AddMinutes(3);
        var wizard = IntPtr.Zero;
        var changed = false;
        var next = "Next";
        var controls = "";
        while (DateTime.UtcNow < limit)
        {
            Thread.Sleep(250);
            if (!changed) wizard = FindWindow("TWizardForm", null);
            if (wizard == IntPtr.Zero || !IsWindowVisible(wizard)) continue;
            var visible = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
            EnumChildWindows(wizard, (control, unused) => {
                if (IsWindowVisible(control) && IsWindowEnabled(control))
                {
                    var label = Read(control).Replace("&", "").Trim();
                    // New Inno versions omit the trailing arrow on the Next button.
                    if (label == "Next >" || label == "Next ❯") label = "Next";
                    visible[label] = control;
                }
                return true;
            }, IntPtr.Zero);
            if (!changed)
            {
                // Only interact with the uniquely identified test installation.
                if (!visible.TryGetValue(marker, out var edit) || !visible.ContainsKey("Browse...")) continue;
                SendMessage(edit, 0x000C, IntPtr.Zero, new StringBuilder(chosen)); // WM_SETTEXT
                if (Read(edit) != chosen) throw new Exception("Destination edit rejected the chosen path");
                changed = true;
            }
            controls = string.Join(", ", visible.Keys);
            if (!visible.TryGetValue(next, out var button)) continue;
            Console.WriteLine("Setup wizard: " + next);
            if (!PostMessage(button, 0x00F5, IntPtr.Zero, IntPtr.Zero)) throw new Exception("Wizard button failed");
            if (next == "Finish") return;
            next = next == "Next" ? "Install" : "Finish";
        }
        throw new TimeoutException($"Installer wizard timed out. Directory changed: {changed}. Waiting for {next}. Visible: {controls}");
    }
}
