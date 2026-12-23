using System.IO;
using System.Runtime.InteropServices;
using DeskBridge.Core.Agent;
using DeskBridge.Core.Localization;
using DeskBridge.Gui.ViewModels;
using DeskBridge.Platform.Windows;
using Forms = System.Windows.Forms;

namespace DeskBridge.Gui;

/// <summary>Files sent from Explorer's menu (Send to, DeskBridge).</summary>
public partial class MainWindow
{
    /// <summary>Files chosen in Explorer: to the other machine, or a menu asks which when there are several.</summary>
    public void SendFromExplorer(HandedFiles handed)
    {
        if (handed.Folders > 0)
            Tell(L.T("Folders are not sent; send the files inside them."));
        if (handed.Unreadable > 0)
            Tell(L.T("{count} of the files cannot be read and are not sent.", ("count", handed.Unreadable)));

        var machines = OtherMachines();
        string? problem = PeerContext() is null ? L.T("Set up Connection and security first.")
            : machines.Count == 0 ? L.T("There are no other machines")
            : null;
        if (handed.Files.Count == 0 || problem is not null)
        {
            if (problem is not null)
                Tell(problem);
            handed.Dispose();
        }
        else if (machines.Count == 1)
        {
            _ = SendHandedAsync(machines[0], handed);
        }
        else
        {
            AskMachine(machines, handed);
        }
    }

    private void AskMachine(IReadOnlyList<MachineVm> machines, HandedFiles handed)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(new Forms.ToolStripMenuItem(L.T("Send {count} files to:", ("count", handed.Files.Count))) { Enabled = false });
        bool chosen = false;
        foreach (var machine in machines)
        {
            menu.Items.Add(machine.ToString(), null, (_, _) =>
            {
                chosen = true;
                _ = SendHandedAsync(machine, handed);
            });
        }
        // It closes before the click arrives: only afterwards is it known whether one was chosen.
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!chosen)
                handed.Dispose();
            menu.Dispose();
        }, System.Windows.Threading.DispatcherPriority.Background);
        menu.Show(Forms.Cursor.Position);
        SetForegroundWindow(menu.Handle); // or a click elsewhere would not close it
    }

    private async Task SendHandedAsync(MachineVm machine, HandedFiles handed)
    {
        using (handed)
        {
            Tell(L.T("Sending {count} files to {machine}…", ("count", handed.Files.Count), ("machine", machine)));
            var files = handed.Files.Select(f => new OutgoingFile(Path.GetFileName(f.Name), f.Length, () => f)).ToList();
            await SendFilesAsync(machine, files, fromExplorer: true);
        }
    }

    /// <summary>The user is in Explorer: also as a notification, even with this window open behind.</summary>
    private void Tell(string text)
    {
        AddLog(text);
        _vm.Status = text;
        Notify(text, always: true);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
}
