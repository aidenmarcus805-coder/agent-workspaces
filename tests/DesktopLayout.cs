// SPDX-License-Identifier: MPL-2.0
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using Quartz.WorkspaceSwitcher;

class DesktopLayout
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static void Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aw-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AGENT_WORKSPACES_DATA_DIR", dir);
        StateStore store = new StateStore();
        try
        {
            File.WriteAllText(store.FilePath, @"{""workspaces"":{}}");
            List<DisplayInfo> screens = new List<DisplayInfo>();
            for (int i = 0; i <= 4; i++)
            {
                screens.Add(new DisplayInfo {
                    Key = "key" + i, DeviceName = "DISPLAY" + i, Primary = i == 0,
                    Adapter = "Virtual", Bounds = new Rectangle(i * 800, 0, 800, 600)
                });
            }
            store.SyncDisplays(screens);
            Check(store.Load().Count == 4, "Primary must be excluded");
            uint pid = (uint)Process.GetCurrentProcess().Id;
            Check(ClaimHomer.RouteFor(pid, store.Load()) == null, "Unexpected default route");
            store.Update(delegate(Dictionary<string, object> root) {
                var ws = Json.Obj(Json.Obj(root, "workspaces"), "display2");
                ws["label"] = "Phone QA";
                ws["routeApps"] = new string[] { Process.GetCurrentProcess().ProcessName + ".exe" };
                return true;
            });
            var target = ClaimHomer.RouteFor(pid, store.Load());
            Check(target != null && target.Label == "Phone QA", "Executable route failed");
            DisplayInfo screen = screens[2];
            screens.RemoveAt(2);
            store.SyncDisplays(screens);
            var lost = StateStore.Find(store.Load(), target.Id);
            Check(!lost.Connected && lost.Generation > target.Generation, "Disconnect must fence old work");
            screen.DeviceName = "DISPLAY27";
            screens.Add(screen);
            store.SyncDisplays(screens);
            var restored = StateStore.Find(store.Load(), target.Id);
            Check(restored.Connected && restored.Label == target.Label && restored.Display == screen.DeviceName, "Lost stable identity");
            Check(store.Load().Count == 4 && !store.SyncDisplays(screens), "Unstable display sync");
            Console.WriteLine("Desktop discovery, routing, disconnect and renumbering passed.");
        }
        finally { Directory.Delete(dir, true); }
    }
}
