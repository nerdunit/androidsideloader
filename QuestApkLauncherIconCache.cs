using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using File = AndroidSideloader.QuestApkLongPathFileAdapter;
using Directory = AndroidSideloader.QuestApkLongPathDirectory;

namespace AndroidSideloader
{
    internal static class QuestApkLauncherIconCache
    {
        private static readonly object Sync = new object();
        private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RookieSideloader", "QuestApkRenamer", "launcher-icons");
        private static readonly string IndexPath = Path.Combine(Root, "index.json");
        private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

        private sealed class CacheEntry
        {
            public string PackageId { get; set; }
            public string ApkSha256 { get; set; }
            public string IconFile { get; set; }
        }

        public static string GetPath(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return null;
            lock (Sync)
            {
                var index = LoadIndex();
                CacheEntry entry;
                if (!index.TryGetValue(packageId, out entry) || !string.Equals(entry.PackageId, packageId, StringComparison.Ordinal) || string.IsNullOrEmpty(entry.IconFile)) return null;
                string path = Path.Combine(Root, entry.IconFile);
                return File.Exists(path) ? path : null;
            }
        }

        public static bool IsCurrent(string packageId, string apkPath)
        {
            if (string.IsNullOrWhiteSpace(packageId) || string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath)) return false;
            try
            {
                string hash = HashFile(apkPath);
                lock (Sync)
                {
                    CacheEntry entry;
                    return LoadIndex().TryGetValue(packageId, out entry) &&
                        string.Equals(entry.PackageId, packageId, StringComparison.Ordinal) &&
                        string.Equals(entry.ApkSha256, hash, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        public static void Invalidate(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return;
            lock (Sync)
            {
                var index = LoadIndex();
                if (index.Remove(packageId)) SaveIndex(index);
            }
        }

        public static string ExtractAndCache(string decodedRoot, string manifestText, string packageId, string apkPath)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return null;
            string hash = HashFile(apkPath);
            string output = hash + ".png";
            string fullOutput = Path.Combine(Root, output);
            string staged = fullOutput + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Bitmap icon = ResolveLauncherIcon(decodedRoot, manifestText))
                {
                    if (icon == null)
                    {
                        lock (Sync)
                        {
                            var index = LoadIndex();
                            index[packageId] = new CacheEntry { PackageId = packageId, ApkSha256 = hash, IconFile = null };
                            SaveIndex(index);
                        }
                        return null;
                    }
                    Directory.CreateDirectory(Root);
                    icon.Save(staged, System.Drawing.Imaging.ImageFormat.Png);
                    if (File.Exists(fullOutput)) File.Replace(staged, fullOutput, null);
                    else File.Move(staged, fullOutput);
                }

                lock (Sync)
                {
                    var index = LoadIndex();
                    index[packageId] = new CacheEntry { PackageId = packageId, ApkSha256 = hash, IconFile = output };
                    SaveIndex(index);
                }
                return fullOutput;
            }
            catch
            {
                try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                Invalidate(packageId);
                throw;
            }
        }

        private static Dictionary<string, CacheEntry> LoadIndex()
        {
            try
            {
                if (File.Exists(IndexPath)) return JsonConvert.DeserializeObject<Dictionary<string, CacheEntry>>(File.ReadAllText(IndexPath)) ?? new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            }
            catch { }
            return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        }

        private static void SaveIndex(Dictionary<string, CacheEntry> index)
        {
            Directory.CreateDirectory(Root);
            string temporary = IndexPath + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(index, Formatting.Indented), new UTF8Encoding(false));
            if (File.Exists(IndexPath)) File.Replace(temporary, IndexPath, null);
            else File.Move(temporary, IndexPath);
        }

        private static Bitmap ResolveLauncherIcon(string decodedRoot, string manifestText)
        {
            XDocument document = XDocument.Parse(manifestText, LoadOptions.None);
            XElement application = document.Root == null ? null : document.Root.Element("application");
            if (application == null) return null;
            string applicationIcon = (string)application.Attribute(Android + "icon");
            string applicationRoundIcon = (string)application.Attribute(Android + "roundIcon");
            var activities = application.Elements().Where(e => e.Name.LocalName == "activity" || e.Name.LocalName == "activity-alias").ToList();
            var launchEntries = activities
                .Select(activity => new
                {
                    Activity = activity,
                    IsQuestVr = HasMainCategory(activity, "com.oculus.intent.category.VR"),
                    IsAndroidLauncher = HasMainCategory(activity, "android.intent.category.LAUNCHER")
                })
                .Where(entry => entry.IsQuestVr || entry.IsAndroidLauncher)
                .OrderByDescending(entry => entry.IsQuestVr)
                .ToList();

            // Resolve explicit entry-point icons before inheriting the application icon.
            // Otherwise a generic application icon on an earlier entry can mask a later
            // Quest VR activity or launcher alias that declares its own icon.
            foreach (var entry in launchEntries)
            {
                XElement activity = entry.Activity;
                string reference = (string)activity.Attribute(Android + "icon");
                if (activity.Name.LocalName == "activity-alias" && string.IsNullOrWhiteSpace(reference))
                {
                    string target = (string)activity.Attribute(Android + "targetActivity");
                    XElement targetActivity = activities.FirstOrDefault(e => e.Name.LocalName == "activity" && ComponentName((string)e.Attribute(Android + "name"), document) == ComponentName(target, document));
                    if (targetActivity != null) reference = (string)targetActivity.Attribute(Android + "icon");
                }
                if (string.IsNullOrWhiteSpace(reference)) continue;
                Bitmap icon = ResolveReference(decodedRoot, reference, new HashSet<string>(StringComparer.Ordinal));
                if (icon != null) return icon;
            }
            Bitmap defaultIcon = ResolveReference(decodedRoot, applicationIcon, new HashSet<string>(StringComparer.Ordinal));
            return defaultIcon ?? ResolveReference(decodedRoot, applicationRoundIcon, new HashSet<string>(StringComparer.Ordinal));
        }

        private static bool HasMainCategory(XElement activity, string categoryName)
        {
            return activity.Elements("intent-filter").Any(filter =>
                filter.Elements("action").Any(action => (string)action.Attribute(Android + "name") == "android.intent.action.MAIN") &&
                filter.Elements("category").Any(category => (string)category.Attribute(Android + "name") == categoryName));
        }

        private static string ComponentName(string name, XDocument manifest)
        {
            if (string.IsNullOrWhiteSpace(name)) return name;
            string package = (string)manifest.Root.Attribute("package") ?? "";
            if (name.StartsWith(".", StringComparison.Ordinal)) return package + name;
            return name.IndexOf('.') < 0 ? package + "." + name : name;
        }

        private static Bitmap ResolveReference(string root, string reference, HashSet<string> visited)
        {
            if (string.IsNullOrWhiteSpace(reference) || !reference.StartsWith("@", StringComparison.Ordinal) || !visited.Add(reference)) return null;
            string type, name;
            if (!TryParseReference(root, reference, out type, out name)) return null;

            foreach (string candidate in FindCandidates(root, type, name))
            {
                if (!candidate.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    Bitmap bitmap = LoadBitmap(candidate);
                    if (bitmap != null) return bitmap;
                    continue;
                }

                try
                {
                    XElement drawable;
                    using (var stream = File.OpenRead(candidate)) drawable = XDocument.Load(stream).Root;
                    if (drawable == null) continue;
                    if (drawable.Name.LocalName == "adaptive-icon")
                    {
                        Bitmap composite = ResolveAdaptiveIcon(root, drawable, visited);
                        if (composite != null) return composite;
                    }
                    else if (drawable.Name.LocalName == "bitmap")
                    {
                        Bitmap bitmap = ResolveReference(root, (string)drawable.Attribute(Android + "src"), visited);
                        if (bitmap != null) return bitmap;
                    }
                    else if (drawable.Name.LocalName == "vector")
                    {
                        Bitmap bitmap = RenderVector(root, drawable);
                        if (bitmap != null) return bitmap;
                    }
                }
                catch { }
            }

            return ResolveValueAlias(root, type, name, visited);
        }

        private static Bitmap ResolveAdaptiveIcon(string root, XElement adaptive, HashSet<string> visited)
        {
            XElement backgroundElement = adaptive.Elements().FirstOrDefault(e => e.Name.LocalName == "background");
            XElement foregroundElement = adaptive.Elements().FirstOrDefault(e => e.Name.LocalName == "foreground");
            if (backgroundElement == null || foregroundElement == null) return null;
            string backgroundRef = (string)backgroundElement.Attribute(Android + "drawable");
            string foregroundRef = (string)foregroundElement.Attribute(Android + "drawable");
            if (string.IsNullOrWhiteSpace(backgroundRef) || string.IsNullOrWhiteSpace(foregroundRef)) return null;

            Color? color = ResolveColor(root, backgroundRef);
            using (Bitmap background = color.HasValue ? null : ResolveReference(root, backgroundRef, new HashSet<string>(visited)))
            using (Bitmap foreground = ResolveReference(root, foregroundRef, new HashSet<string>(visited)))
            {
                if (!color.HasValue && background == null || foreground == null) return null;
                var result = new Bitmap(432, 432, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics graphics = Graphics.FromImage(result))
                {
                    graphics.Clear(color ?? Color.Transparent);
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    if (background != null) graphics.DrawImage(background, FitRect(background.Width, background.Height, 0, 0, 432, 432));
                    graphics.DrawImage(foreground, FitRect(foreground.Width, foreground.Height, 0, 0, 432, 432));
                }
                return result;
            }
        }

        private static Bitmap RenderVector(string root, XElement vector)
        {
            if (vector.Descendants().Any(e => e.Name.LocalName == "clip-path")) return null;
            float viewportWidth, viewportHeight;
            if (!float.TryParse((string)vector.Attribute(Android + "viewportWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out viewportWidth) ||
                !float.TryParse((string)vector.Attribute(Android + "viewportHeight"), NumberStyles.Float, CultureInfo.InvariantCulture, out viewportHeight) || viewportWidth <= 0 || viewportHeight <= 0) return null;

            var result = new Bitmap(432, 432, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(result))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.ScaleTransform(432f / viewportWidth, 432f / viewportHeight);
                    foreach (XElement element in vector.Descendants().Where(e => e.Name.LocalName == "path"))
                    {
                        string data = (string)element.Attribute(Android + "pathData");
                        if (string.IsNullOrWhiteSpace(data)) continue;
                        GraphicsPath path;
                        if (!TryParseVectorPath(data, out path)) { result.Dispose(); return null; }
                        using (path)
                        {
                            ApplyVectorGroups(path, element, vector);
                            string fillValue = (string)element.Attribute(Android + "fillColor");
                            Color? fill = ResolveColor(root, fillValue);
                            if (fill.HasValue)
                            {
                                float alpha;
                                if (float.TryParse((string)element.Attribute(Android + "fillAlpha"), NumberStyles.Float, CultureInfo.InvariantCulture, out alpha))
                                    fill = Color.FromArgb((int)(fill.Value.A * Math.Max(0, Math.Min(1, alpha))), fill.Value);
                                using (var brush = new SolidBrush(fill.Value)) graphics.FillPath(brush, path);
                            }
                            string strokeValue = (string)element.Attribute(Android + "strokeColor");
                            Color? stroke = ResolveColor(root, strokeValue);
                            if (stroke.HasValue)
                            {
                                float width;
                                if (!float.TryParse((string)element.Attribute(Android + "strokeWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out width)) width = 1;
                                float strokeAlpha;
                                if (float.TryParse((string)element.Attribute(Android + "strokeAlpha"), NumberStyles.Float, CultureInfo.InvariantCulture, out strokeAlpha))
                                    stroke = Color.FromArgb((int)(stroke.Value.A * Math.Max(0, Math.Min(1, strokeAlpha))), stroke.Value);
                                using (var pen = new Pen(stroke.Value, Math.Max(0.1f, width))) graphics.DrawPath(pen, path);
                            }
                        }
                    }
                }
                return result;
            }
            catch
            {
                result.Dispose();
                return null;
            }
        }

        private static void ApplyVectorGroups(GraphicsPath path, XElement element, XElement vector)
        {
            foreach (XElement group in element.Ancestors().Where(e => e.Name.LocalName == "group").Reverse())
            {
                float pivotX = Number(group, "pivotX", 0), pivotY = Number(group, "pivotY", 0);
                float scaleX = Number(group, "scaleX", 1), scaleY = Number(group, "scaleY", 1);
                float rotation = Number(group, "rotation", 0), translateX = Number(group, "translateX", 0), translateY = Number(group, "translateY", 0);
                using (var matrix = new Matrix())
                {
                    matrix.Translate(-pivotX, -pivotY, MatrixOrder.Append);
                    matrix.Scale(scaleX, scaleY, MatrixOrder.Append);
                    matrix.Rotate(rotation, MatrixOrder.Append);
                    matrix.Translate(pivotX + translateX, pivotY + translateY, MatrixOrder.Append);
                    path.Transform(matrix);
                }
            }
            path.FillMode = ((string)element.Attribute(Android + "fillType") == "evenOdd") ? FillMode.Alternate : FillMode.Winding;
        }

        private static float Number(XElement element, string name, float fallback)
        {
            float value;
            return float.TryParse((string)element.Attribute(Android + name), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        private static bool TryParseVectorPath(string data, out GraphicsPath path)
        {
            path = new GraphicsPath();
            try
            {
                var tokens = Regex.Matches(data, "[a-zA-Z]|[-+]?(?:\\d*\\.)?\\d+(?:[eE][-+]?\\d+)?").Cast<Match>().Select(m => m.Value).ToList();
                int i = 0; char command = '\0'; PointF current = PointF.Empty, start = PointF.Empty, cubic = PointF.Empty, quadratic = PointF.Empty;
                char previous = '\0';
                while (i < tokens.Count)
                {
                    if (tokens[i].Length == 1 && char.IsLetter(tokens[i][0])) command = tokens[i++][0];
                    if (command == '\0' || "MmLlHhVvCcSsQqTtZz".IndexOf(command) < 0) { path.Dispose(); path = null; return false; }
                    bool relative = char.IsLower(command); char upper = char.ToUpperInvariant(command);
                    if (upper == 'Z') { path.CloseFigure(); current = start; previous = command; command = '\0'; continue; }
                    int count = upper == 'C' ? 6 : upper == 'S' || upper == 'Q' ? 4 : upper == 'M' || upper == 'L' || upper == 'T' ? 2 : 1;
                    if (i + count > tokens.Count || tokens.Skip(i).Take(count).Any(t => t.Length == 1 && char.IsLetter(t[0]))) { path.Dispose(); path = null; return false; }
                    float[] v = new float[count];
                    for (int n = 0; n < count; n++) if (!float.TryParse(tokens[i++], NumberStyles.Float, CultureInfo.InvariantCulture, out v[n])) { path.Dispose(); path = null; return false; }
                    Func<float, float, PointF> point = (px, py) => relative ? new PointF(current.X + px, current.Y + py) : new PointF(px, py);
                    if (upper == 'M') { current = point(v[0], v[1]); path.StartFigure(); start = current; command = relative ? 'l' : 'L'; }
                    else if (upper == 'L') { PointF next = point(v[0], v[1]); path.AddLine(current, next); current = next; }
                    else if (upper == 'H') { PointF next = new PointF(relative ? current.X + v[0] : v[0], current.Y); path.AddLine(current, next); current = next; }
                    else if (upper == 'V') { PointF next = new PointF(current.X, relative ? current.Y + v[0] : v[0]); path.AddLine(current, next); current = next; }
                    else if (upper == 'C') { PointF c1=point(v[0],v[1]), c2=point(v[2],v[3]), next=point(v[4],v[5]); path.AddBezier(current,c1,c2,next); current=next; cubic=c2; }
                    else if (upper == 'S') { PointF c1 = (char.ToUpperInvariant(previous)=='C'||char.ToUpperInvariant(previous)=='S') ? new PointF(2*current.X-cubic.X,2*current.Y-cubic.Y) : current; PointF c2=point(v[0],v[1]), next=point(v[2],v[3]); path.AddBezier(current,c1,c2,next); current=next; cubic=c2; }
                    else if (upper == 'Q' || upper == 'T') { PointF c1 = upper=='T' && (char.ToUpperInvariant(previous)=='Q'||char.ToUpperInvariant(previous)=='T') ? new PointF(2*current.X-quadratic.X,2*current.Y-quadratic.Y) : (upper=='T' ? current : point(v[0],v[1])); PointF next = upper=='T' ? point(v[0],v[1]) : point(v[2],v[3]); PointF c2 = new PointF(next.X + (2f/3f)*(c1.X-next.X), next.Y+(2f/3f)*(c1.Y-next.Y)); PointF c1c = new PointF(current.X+(2f/3f)*(c1.X-current.X), current.Y+(2f/3f)*(c1.Y-current.Y)); path.AddBezier(current,c1c,c2,next); current=next; quadratic=c1; }
                    previous = command;
                }
                return true;
            }
            catch { if (path != null) path.Dispose(); path = null; return false; }
        }

        private static Rectangle FitRect(int sourceWidth, int sourceHeight, int x, int y, int width, int height)
        {
            float scale = Math.Min((float)width / sourceWidth, (float)height / sourceHeight);
            int w = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            int h = Math.Max(1, (int)Math.Round(sourceHeight * scale));
            return new Rectangle(x + (width - w) / 2, y + (height - h) / 2, w, h);
        }

        private static Color? ResolveColor(string root, string reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            if (reference.StartsWith("#", StringComparison.Ordinal))
            {
                string hex = reference.Substring(1);
                uint value;
                if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return null;
                if (hex.Length == 6) return Color.FromArgb(255, (int)(value >> 16), (int)((value >> 8) & 255), (int)(value & 255));
                if (hex.Length == 8) return Color.FromArgb((int)(value >> 24), (int)((value >> 16) & 255), (int)((value >> 8) & 255), (int)(value & 255));
                return null;
            }
            string type, name;
            if (!TryParseReference(root, reference, out type, out name) || type != "color") return null;
            foreach (string file in Directory.GetFiles(Path.Combine(root, "res"), "*.xml", SearchOption.AllDirectories))
            {
                if (!Path.GetDirectoryName(file).Contains("values")) continue;
                try
                {
                    XElement element;
                    using (var stream = File.OpenRead(file)) element = XDocument.Load(stream).Root.Elements().FirstOrDefault(e => e.Name.LocalName == "color" && (string)e.Attribute("name") == name);
                    if (element != null) return ResolveColor(root, element.Value.Trim());
                }
                catch { }
            }
            return null;
        }

        private static Bitmap ResolveValueAlias(string root, string type, string name, HashSet<string> visited)
        {
            string res = Path.Combine(root, "res");
            if (!Directory.Exists(res)) return null;
            foreach (string file in Directory.GetFiles(res, "*.xml", SearchOption.AllDirectories))
            {
                if (!Path.GetDirectoryName(file).Contains("values")) continue;
                try
                {
                    XDocument values;
                    using (var stream = File.OpenRead(file)) values = XDocument.Load(stream);
                    foreach (XElement element in values.Root.Elements())
                    {
                        string elementType = element.Name.LocalName == "item" ? (string)element.Attribute("type") : element.Name.LocalName;
                        if (!string.Equals(elementType, type, StringComparison.Ordinal) || !string.Equals((string)element.Attribute("name"), name, StringComparison.Ordinal)) continue;
                        return ResolveReference(root, element.Value.Trim(), visited);
                    }
                }
                catch { }
            }
            return null;
        }

        private static IEnumerable<string> FindCandidates(string root, string type, string name)
        {
            string res = Path.Combine(root, "res");
            if (!Directory.Exists(res)) yield break;
            var candidates = new List<Tuple<string, int, long>>();
            foreach (string file in Directory.GetFiles(res, name + ".*", SearchOption.AllDirectories))
            {
                string folder = Path.GetFileName(Path.GetDirectoryName(file));
                if (!folder.Equals(type, StringComparison.OrdinalIgnoreCase) && !folder.StartsWith(type + "-", StringComparison.OrdinalIgnoreCase)) continue;
                int score = QualifierScore(folder, file);
                long area = 0;
                try { using (var image = LoadBitmap(file)) area = (long)image.Width * image.Height; } catch { }
                candidates.Add(Tuple.Create(file, score, area));
            }
            foreach (var item in candidates.OrderByDescending(c => c.Item2).ThenByDescending(c => c.Item3)) yield return item.Item1;
        }

        private static int QualifierScore(string folder, string file)
        {
            if (folder.IndexOf("anydpi", StringComparison.OrdinalIgnoreCase) >= 0 && file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && IsAdaptive(file)) return 10000;
            int density = folder.IndexOf("xxxhdpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 4 :
                folder.IndexOf("xxhdpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 3 :
                folder.IndexOf("xhdpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 2 :
                folder.IndexOf("hdpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 :
                folder.IndexOf("mdpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 :
                folder.IndexOf("anydpi", StringComparison.OrdinalIgnoreCase) >= 0 ? 5 : -1;
            int configPenalty = folder.Split('-').Length - 1;
            return (density + 2) * 100 - configPenalty;
        }

        private static bool IsAdaptive(string file)
        {
            try { using (var stream = File.OpenRead(file)) return XDocument.Load(stream).Root.Name.LocalName == "adaptive-icon"; }
            catch { return false; }
        }

        private static Bitmap LoadBitmap(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var source = Image.FromStream(stream)) return new Bitmap(source);
            }
            catch { return null; }
        }

        private static bool TryParseReference(string root, string reference, out string type, out string name)
        {
            type = name = null;
            if (string.IsNullOrWhiteSpace(reference)) return false;
            if (reference.StartsWith("@0x", StringComparison.OrdinalIgnoreCase))
            {
                string id = reference.Substring(1);
                string publicXml = Path.Combine(root, "res", "values", "public.xml");
                if (!File.Exists(publicXml)) return false;
                try
                {
                    XElement resource;
                    using (var stream = File.OpenRead(publicXml)) resource = XDocument.Load(stream).Root.Elements("public").FirstOrDefault(e => string.Equals((string)e.Attribute("id"), id, StringComparison.OrdinalIgnoreCase));
                    if (resource == null) return false;
                    type = (string)resource.Attribute("type");
                    name = (string)resource.Attribute("name");
                    return !string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(name);
                }
                catch { return false; }
            }
            int slash = reference.IndexOf('/');
            if (slash < 2 || slash == reference.Length - 1) return false;
            string left = reference.Substring(1, slash - 1);
            if (left.IndexOf(':') >= 0) left = left.Substring(left.LastIndexOf(':') + 1);
            type = left;
            name = reference.Substring(slash + 1);
            int dot = name.IndexOf('.');
            if (dot >= 0) name = name.Substring(0, dot);
            return !string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(name);
        }

        private static string HashFile(string path)
        {
            using (var stream = File.OpenRead(path)) using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}
