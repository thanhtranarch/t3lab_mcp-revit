using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace T3LabRevit.Loader
{
    /// <summary>
    /// The ribbon icons of T3Lab Revit MCP and T3Lab CAD MCP (same file in both repos, other namespace): the owner's
    /// 2026-12-18 choice: ink + the T3Lab orange gradient (amber to deep orange). Agent Cursors = dart + AI sparkle,
    /// Update = ring + up arrow, MCP Connection = two blocks and a node wired through a hollow hub, one orange node plugging
    /// in. PNGs embedded from Icons\ as "T3Icons.mcp-&lt;name&gt;-&lt;size&gt;-&lt;light|night&gt;.png". Names: settings
    /// (MCP Connection), cursors (Agent Cursors), reload (Update). 32 px for the large button, 16 px (drawn on whole pixels)
    /// for the small one; night on a dark ribbon. Sources: mcp-addin-icons/v4 (export_final.py) of the design work.
    /// </summary>
    internal static class T3Icons
    {
        public static readonly string[] Names = { "settings", "cursors", "reload" };

        public static string ResourceName(string name, int size, bool dark) =>
            "T3Icons.mcp-" + name + "-" + size + "-" + (dark ? "night" : "light") + ".png";

        /// <summary>Icon of size x size pixels at 96 DPI (32 large, 16 small), or null.</summary>
        /// <remarks>Exactly the ribbon slot: AutoCAD shows a bitmap at its pixel size and ignores its DPI (a 64 px image at 192 DPI
        /// showed only its top-left quarter), and the host scales it on high-DPI screens like its own icons. The PNGs carry no
        /// DPI, so WPF reads them at 96.</remarks>
        public static ImageSource Get(string name, int size, bool dark)
        {
            try
            {
                using (Stream s = typeof(T3Icons).Assembly.GetManifestResourceStream(ResourceName(name, size, dark)))
                {
                    if (s == null) return null;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;   // read now: the stream closes below
                    bmp.StreamSource = s;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch (System.Exception) { return null; }   // a button without an icon is better than no ribbon
        }
    }
}
