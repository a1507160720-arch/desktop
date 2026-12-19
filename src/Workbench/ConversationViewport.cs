using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed class ConversationViewport
    {
        internal double? OverviewHeight, WidthShare, EditorHeight;
        private readonly string path;
        private const string FileName = "conversation-viewport.txt";

        internal ConversationViewport(string directory)
        {
            path = Path.Combine(directory, FileName);
            try
            {
                var parts = File.ReadAllText(path).Split('|');
                if (parts.Length != 4 || parts[0] != "1") return;
                OverviewHeight = Parse(parts[1], 40, 2000);
                WidthShare = Parse(parts[2], 0.08, 0.92);
                EditorHeight = Parse(parts[3], 0, 290);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static double? Parse(string text, double min, double max)
        {
            double value;
            return Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                value >= min && value <= max ? (double?)value : null;
        }

        private static string Format(double? value)
        { return value.HasValue ? value.Value.ToString("R", CultureInfo.InvariantCulture) : ""; }

        internal static double FitOverview(double height, double available, bool compact)
        {
            double cap = Math.Max(40, available - 240);
            if (compact) cap = Math.Min(104, cap);
            return Math.Min(cap, Math.Max(40, height));
        }

        internal void Save()
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, String.Join("|", "1", Format(OverviewHeight), Format(WidthShare), Format(EditorHeight)), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
