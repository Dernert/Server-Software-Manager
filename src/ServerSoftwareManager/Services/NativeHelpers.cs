using System.Runtime.InteropServices;
using System.Text;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Minimaler Lesezugriff auf SQLite über winsqlite3.dll (Teil von Windows 10 / Server 2016 und neuer).
/// Kein zusätzliches Paket, keine mitgelieferte native DLL.
/// </summary>
internal sealed class WinSqlite : IDisposable
{
    private const string Dll = "winsqlite3.dll";
    private const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_DONE = 101;
    private const int SQLITE_OPEN_READONLY = 0x1;

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int col);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);

    private IntPtr _db;

    public WinSqlite(string path)
    {
        var rc = sqlite3_open_v2(Utf8z(path), out _db, SQLITE_OPEN_READONLY, IntPtr.Zero);
        if (rc != SQLITE_OK) throw new InvalidOperationException($"SQLite: {path} nicht lesbar ({rc} {Error()})");
    }

    /// <summary>Führt eine Abfrage aus und ruft pro Zeile den Callback mit dem Leser auf.</summary>
    public void Query(string sql, Action<Row> onRow)
    {
        if (sqlite3_prepare_v2(_db, Utf8z(sql), -1, out var stmt, IntPtr.Zero) != SQLITE_OK)
            throw new InvalidOperationException($"SQLite: {Error()} ({sql})");
        try
        {
            var row = new Row(stmt);
            int rc;
            while ((rc = sqlite3_step(stmt)) == SQLITE_ROW) onRow(row);
            if (rc != SQLITE_DONE) throw new InvalidOperationException($"SQLite: {Error()}");
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    public readonly struct Row
    {
        private readonly IntPtr _stmt;
        internal Row(IntPtr stmt) => _stmt = stmt;

        public string? Text(int col)
        {
            var p = sqlite3_column_text(_stmt, col);
            return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p, sqlite3_column_bytes(_stmt, col));
        }

        public long Int(int col) => sqlite3_column_int64(_stmt, col);

        public byte[]? Blob(int col)
        {
            var p = sqlite3_column_blob(_stmt, col);
            var n = sqlite3_column_bytes(_stmt, col);
            if (p == IntPtr.Zero || n == 0) return null;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return b;
        }
    }

    private string Error() => _db == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "";

    private static byte[] Utf8z(string s) => Encoding.UTF8.GetBytes(s + "\0");

    public void Dispose()
    {
        if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
        _db = IntPtr.Zero;
    }
}

/// <summary>Entpackt MSZIP-Daten im Puffer-Format der Windows Compression API (cabinet.dll), wie sie winget nutzt (.mszyml).</summary>
internal static class Mszip
{
    private const uint COMPRESS_ALGORITHM_MSZIP = 2;

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr routines, out IntPtr handle);
    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool Decompress(IntPtr handle, byte[] src, nuint srcSize, byte[]? dst, nuint dstSize, out nuint size);
    [DllImport("cabinet.dll")]
    private static extern bool CloseDecompressor(IntPtr handle);

    public static byte[] Decompress(byte[] src)
    {
        if (!CreateDecompressor(COMPRESS_ALGORITHM_MSZIP, IntPtr.Zero, out var h))
            throw new InvalidOperationException($"MSZIP: CreateDecompressor {Marshal.GetLastWin32Error()}");
        try
        {
            Decompress(h, src, (nuint)src.Length, null, 0, out var need);
            var dst = new byte[need];
            if (!Decompress(h, src, (nuint)src.Length, dst, need, out var got))
                throw new InvalidOperationException($"MSZIP: Decompress {Marshal.GetLastWin32Error()}");
            return got == need ? dst : dst[..(int)got];
        }
        finally
        {
            CloseDecompressor(h);
        }
    }
}
