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

    [STAThread]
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
                ws["routeApps"] = new string[] { Process.GetCurrentProcess().MainModule.FileName };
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
            foreach (float scale in new float[] { 1f, 1.5f, 2f })
            using (PipDock dock = new PipDock(scale))
            {
                var spaces = store.Load();
                foreach (WorkspaceInfo space in spaces) space.Bounds = new Rectangle(space.Bounds.Location, new Size(1920, 1080));
                spaces[0].Label = "Mobile QA";
                spaces[0].Status = "paused";
                spaces[1].Label = "Studio";
                spaces[3].Label = "Web preview";
                spaces[1].Status = "takeover";
                spaces[2].Connected = false;
                spaces[2].Label = "Long workspace name for testing";
                dock.SetData(spaces, new Dictionary<string, ActivityInfo> {
                    { spaces[3].Id, new ActivityInfo { State = "busy", At = StateStore.NowMs() } }
                });
                dock.CreateControl();
                dock.Relayout();
                foreach (bool dark in new bool[] { true, false })
                {
                    Glass.ApplyPalette(dark, false, false, Color.DodgerBlue);
                    dock.RefreshTheme();
                    Check(Glass.Dark == dark && !Glass.Transparent, "Opaque preference ignored");
                    using (Bitmap image = new Bitmap(dock.Width, dock.Height))
                    {
                        dock.DrawToBitmap(image, dock.ClientRectangle);
                        Color surface = image.GetPixel(4, 4);
                        Check(surface.ToArgb() == image.GetPixel(image.Width - 5, 0).ToArgb() &&
                            surface.ToArgb() == image.GetPixel(4, image.Height - 5).ToArgb(), "Unexpected surface highlight");
                        Check((surface.GetBrightness() < 0.5f) == dark, "Dock palette mismatch");
                        string preview = Environment.GetEnvironmentVariable("AW_THEME_PREVIEW");
                        if (preview != null) image.Save(Path.Combine(preview, (dark ? "dark" : "light") + (int)(scale * 100) + ".png"));
                    }
                }
                Glass.ApplyPalette(true, true, true, Color.Purple);
                Check(!Glass.Transparent && Glass.TextPrimary == SystemColors.WindowText, "Contrast override failed");
                Glass.Refresh();
            }
            Check(Direct.Painted, "Direct2D rendering did not run");
            Console.WriteLine("Dock light, dark and contrast checks passed.");
            Console.WriteLine("Desktop discovery, routing, disconnect and renumbering passed.");
        }
        finally { Directory.Delete(dir, true); }
    }
}
