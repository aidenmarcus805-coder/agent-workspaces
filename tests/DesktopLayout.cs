// SPDX-License-Identifier: MPL-2.0
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using System.Reflection;
using Quartz.WorkspaceSwitcher;

class DesktopLayout
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static void Click(PipDock dock, int x, int y)
    {
        var e = new MouseEventArgs(MouseButtons.Left, 1, x, y, 0);
        foreach (string method in new[] { "OnMouseMove", "OnMouseDown", "OnMouseUp" })
            typeof(PipDock).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(dock, new object[] { e });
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
                if (scale == 1)
                {
                    string action = "";
                    dock.BringRequested += id => action = "bring " + id;
                    dock.OpenRequested += id => action = "view " + id;
                    dock.ToggleRequested += id => action = "toggle " + id;
                    Click(dock, 310, 94);
                    Check(action == "bring " + spaces[0].Id, "Bring action");
                    Click(dock, 346, 94);
                    Check(action == "toggle " + spaces[0].Id, "Resume action");
                    Click(dock, 88, 94);
                    Check(action == "view " + spaces[0].Id, "View action");
                    Click(dock, 310, 246);
                    Check(action == "view " + spaces[2].Id, "Offline workspace cannot bring");
                    using (var mark = new SelectionMark())
                    {
                        Glass.Motion = true;
                        Check(mark.Place(dock.Handle, new Rectangle(4, 56, 3, 24), Glass.Accent), "Windows Composition attach");
                        Check(mark.Place(dock.Handle, new Rectangle(4, 132, 3, 24), Glass.Accent), "Spring transition");
                        mark.Hide();
                        Application.DoEvents();
                        Console.WriteLine("Windows Composition attached, moved and hid the indicator.");
                    }
                }
                Glass.ApplyPalette(true, true, true, Color.Purple);
                Check(!Glass.Motion && !Glass.Transparent && Glass.TextPrimary == SystemColors.WindowText, "Contrast override failed");
                dock.RefreshTheme();
                using (var image = new Bitmap(dock.Width, dock.Height))
                {
                    dock.DrawToBitmap(image, dock.ClientRectangle);
                    Check(image.GetPixel(3,3).ToArgb() == SystemColors.Window.ToArgb(), "Contrast surface ignored");
                }
                Glass.Refresh();
            }
            using (var pill = new TakeoverPill())
            using (var overlay = new OverlayForm(store, new TakeoverManager(store, pill)))
            {
                overlay.EnsureHandle();
                overlay.ClientSize = new Size(1024, 640);
                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var form = typeof(OverlayForm);
                var watch = (Stopwatch)form.GetField("openWatch", flags).GetValue(overlay);
                var selection = (SelectionMark)form.GetField("selection",flags).GetValue(overlay);
                watch.Start();
                form.GetField("currentId", flags).SetValue(overlay, store.Load()[0].Id);
                form.GetField("currentBounds", flags).SetValue(overlay, new Rectangle(0,0,1280,720));
                form.GetMethod("SetSpaces",flags).Invoke(overlay, new object[] { store.Load() });
                foreach (bool dark in new[] { false, true })
                {
                    Glass.ApplyPalette(dark, false, false, Color.DodgerBlue);
                    overlay.RefreshTheme();
                    using (var image = new Bitmap(1024,640,System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                    using (var g = Graphics.FromImage(image))
                    {
                        using (var context = new BufferedGraphicsContext())
                        using (var buffer = context.Allocate(g, overlay.ClientRectangle))
                        {
                            buffer.Graphics.Clear(Glass.Canvas);
                            form.GetMethod("PaintSegments",flags).Invoke(overlay,new object[] {buffer.Graphics});
                            if (watch.IsRunning)
                            {
                                Check(!selection.Attached, "Composition blocked first paint");
                                watch.Reset();
                            }
                            else if (Glass.Motion) Check(selection.Attached, "Missing rest-state composition");
                            form.GetMethod("PaintBottomRow",flags).Invoke(overlay,new object[] {buffer.Graphics});
                            buffer.Render(g);
                        }
                        Rectangle top = (Rectangle)form.GetField("topPill",flags).GetValue(overlay);
                        Rectangle bottom = (Rectangle)form.GetField("bottomRow",flags).GetValue(overlay);
                        Rectangle frame = (Rectangle)form.GetField("viewport",flags).GetValue(overlay);
                        Check(top.Bottom < frame.Top && bottom.Top > frame.Bottom, "Controls overlap the preview");
                        string preview = Environment.GetEnvironmentVariable("AW_THEME_PREVIEW");
                        if (preview != null)
                        {
                            using (var strip = new Bitmap(1024,160))
                            using (var canvas = Graphics.FromImage(strip))
                            {
                                canvas.Clear(Glass.Canvas);
                                canvas.DrawImage(image,new Rectangle(0,0,1024,80),new Rectangle(0,top.Top - 18,1024,80),GraphicsUnit.Pixel);
                                canvas.DrawImage(image,new Rectangle(0,80,1024,80),new Rectangle(0,bottom.Top - 18,1024,80),GraphicsUnit.Pixel);
                                strip.Save(Path.Combine(preview,dark ? "controls-dark.png" : "controls-light.png"));
                            }
                        }
                    }
                }
            }
            Check(Direct.Painted, "Direct2D rendering did not run");
            Console.WriteLine("Dock light, dark and contrast checks passed.");
            Console.WriteLine("Desktop discovery, routing, disconnect and renumbering passed.");
        }
        finally { Directory.Delete(dir, true); }
    }
}
