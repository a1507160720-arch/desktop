using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed class WorkBuddySession
    {
        internal string Directory, Status, Model, Permission, Title;
        internal bool UniqueTitle;
        internal long LastActivityMs;
        internal long UpdatedMs;
    }

    internal static class WorkBuddySessions
    {
        private const int ReadOnly = 1;
        private const int Row = 100;
        private const int Done = 101;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr database);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr database, string sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr statement, int index, string value, int length, IntPtr destructor);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);

        internal static bool? Exists(string target, string databasePath = null)
        {
            return Query(target, databasePath, "1", null);
        }

        internal static WorkBuddySession Inspect(string target, string databasePath, bool desktopProof = false)
        {
            WorkBuddySession result = null;
            string fields = desktopProof ?
                "cwd, status, model, permission_mode, coalesce(last_activity_at,0), coalesce(updated_at,0), coalesce(nullif(custom_title,''),title), " +
                "(SELECT count(*) FROM sessions other WHERE other.deleted_at IS NULL AND " +
                "coalesce(nullif(other.custom_title,''),other.title)=coalesce(nullif(sessions.custom_title,''),sessions.title))" :
                "cwd, status, model, permission_mode, coalesce(last_activity_at,0), coalesce(updated_at,0)";
            Query(target, databasePath, fields, statement => result = new WorkBuddySession {
                Directory = ReadText(statement, 0), Status = ReadText(statement, 1), Model = ReadText(statement, 2),
                Permission = ReadText(statement, 3), LastActivityMs = EpochMs(ReadText(statement, 4)), UpdatedMs = EpochMs(ReadText(statement, 5)),
                Title = desktopProof ? ReadText(statement, 6) : null,
                UniqueTitle = desktopProof && ReadText(statement, 7) == "1"
            });
            return result;
        }

        private static long EpochMs(string value)
        {
            long parsed;
            return Int64.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out parsed) && parsed > 0 ? parsed : 0;
        }

        private static string ReadText(IntPtr statement, int index)
        {
            var pointer = sqlite3_column_text(statement, index);
            if (pointer == IntPtr.Zero) return null;
            var bytes = new byte[sqlite3_column_bytes(statement, index)];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static bool? Query(string target, string databasePath, string columns, Action<IntPtr> read)
        {
            string id = WorkBindings.WorkBuddyId(target);
            if (id == null) return false;
            string path = databasePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy", "workbuddy.db");
            if (!File.Exists(path)) return null;

            IntPtr database = IntPtr.Zero;
            IntPtr statement = IntPtr.Zero;
            try
            {
                if (sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out database, ReadOnly, IntPtr.Zero) != 0) return null;
                if (sqlite3_prepare_v2(database, "SELECT " + columns + " FROM sessions WHERE id = ? AND deleted_at IS NULL LIMIT 1",
                    -1, out statement, IntPtr.Zero) != 0) return null;
                if (sqlite3_bind_text(statement, 1, id, -1, new IntPtr(-1)) != 0) return null;
                int result = sqlite3_step(statement);
                if (result == Row && read != null) read(statement);
                return result == Row ? true : result == Done ? (bool?)false : null;
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (database != IntPtr.Zero) sqlite3_close(database);
            }
        }

        internal static void Probe(WorkContact contact, bool demo)
        {
            if (contact.Target == null) return;
            if (demo) { contact.LiveStatus = "演示数据未连接实际对话"; return; }
            bool? found = Exists(contact.Target);
            contact.ExactMatches = found.HasValue ? (found.Value ? 1 : 0) : (int?)null;
            contact.LiveStatus = !WorkBindings.HasNativeProtocol("workbuddy") ? "本机入口未注册" :
                found == true ? "已核对本机原对话" : found == false ? "本机未找到此原对话" : "本机已注册入口，原对话待核对";
        }
    }
}
