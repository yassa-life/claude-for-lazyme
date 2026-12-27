using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Windows ships both libraries, so the app needs nothing installed.
static class Sqlite
{
    const string Dll = "winsqlite3.dll";
    [DllImport(Dll)] static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Dll)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int len, out IntPtr st, IntPtr tail);
    [DllImport(Dll)] static extern int sqlite3_step(IntPtr st);
    [DllImport(Dll)] static extern int sqlite3_finalize(IntPtr st);
    [DllImport(Dll)] static extern long sqlite3_column_int64(IntPtr st, int i);
    [DllImport(Dll)] static extern IntPtr sqlite3_column_blob(IntPtr st, int i);
    [DllImport(Dll)] static extern int sqlite3_column_bytes(IntPtr st, int i);
    [DllImport(Dll)] static extern IntPtr sqlite3_errmsg(IntPtr db);

    public struct Row
    {
        internal IntPtr St;
        public long Int(int i) { return sqlite3_column_int64(St, i); }
        public byte[] Blob(int i)
        {
            IntPtr p = sqlite3_column_blob(St, i);
            var b = new byte[p == IntPtr.Zero ? 0 : sqlite3_column_bytes(St, i)];
            if (b.Length > 0) Marshal.Copy(p, b, 0, b.Length);
            return b;
        }
        public string Text(int i) { return Encoding.UTF8.GetString(Blob(i)); }
    }

    static byte[] Z(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }

    // Always read-only: another program owns these databases.
    public static void Query(string file, string sql, Action<Row> each)
    {
        IntPtr db, st = IntPtr.Zero;
        int rc = sqlite3_open_v2(Z(file), out db, 1, IntPtr.Zero);
        try
        {
            if (rc == 0) { sqlite3_busy_timeout(db, 1500); rc = sqlite3_prepare_v2(db, Z(sql), -1, out st, IntPtr.Zero); }
            if (rc == 0) while ((rc = sqlite3_step(st)) == 100) each(new Row { St = st });
            if (rc != 0 && rc != 101) throw new IOException(Path.GetFileName(file) + ": " + Marshal.PtrToStringAnsi(sqlite3_errmsg(db)));
        }
        finally { if (st != IntPtr.Zero) sqlite3_finalize(st); sqlite3_close(db); }
    }
}

// Codex compresses old sessions to .zst, which .NET Framework cannot open but Windows' own archive library can.
class ZstStream : Stream
{
    const string Dll = "archiveint.dll";
    const CallingConvention C = CallingConvention.Cdecl;
    [DllImport(Dll, CallingConvention = C)] static extern IntPtr archive_read_new();
    [DllImport(Dll, CallingConvention = C)] static extern int archive_read_support_filter_all(IntPtr a);
    [DllImport(Dll, CallingConvention = C)] static extern int archive_read_support_format_raw(IntPtr a);
    [DllImport(Dll, CallingConvention = C, CharSet = CharSet.Unicode)] static extern int archive_read_open_filename_w(IntPtr a, string file, IntPtr block);
    [DllImport(Dll, CallingConvention = C)] static extern int archive_read_next_header(IntPtr a, out IntPtr entry);
    [DllImport(Dll, CallingConvention = C)] static extern IntPtr archive_read_data(IntPtr a, byte[] buf, IntPtr n);
    [DllImport(Dll, CallingConvention = C)] static extern int archive_read_free(IntPtr a);
    IntPtr a;

    public ZstStream(string file)
    {
        IntPtr entry;
        a = archive_read_new();
        archive_read_support_filter_all(a);
        archive_read_support_format_raw(a);
        if (archive_read_open_filename_w(a, file, (IntPtr)(1 << 18)) != 0 || archive_read_next_header(a, out entry) != 0)
        { Dispose(); throw new IOException("Cannot open " + Path.GetFileName(file)); }
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (offset != 0) throw new NotSupportedException();
        long n = (long)archive_read_data(a, buffer, (IntPtr)count);
        if (n < 0) throw new IOException("Damaged compressed session");
        return (int)n;
    }
    protected override void Dispose(bool d) { if (a != IntPtr.Zero) { archive_read_free(a); a = IntPtr.Zero; } base.Dispose(d); }
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return false; } }
    public override long Length { get { throw new NotSupportedException(); } }
    public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
    public override void SetLength(long v) { throw new NotSupportedException(); }
    public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
}

// Just enough protobuf to read Antigravity's usage records.
static class Proto
{
    public struct Field { public int Id; public ulong Num; public byte[] Data; }

    static ulong Varint(byte[] b, ref int i)
    {
        ulong r = 0;
        for (int s = 0; s < 70; s += 7) { byte x = b[i++]; r |= (ulong)(x & 127) << s; if (x < 128) return r; }
        throw new InvalidDataException();
    }
    public static List<Field> Read(byte[] b)
    {
        var o = new List<Field>();
        for (int i = 0; i < b.Length;)
        {
            ulong tag = Varint(b, ref i);
            var f = new Field { Id = (int)(tag >> 3) };
            int wire = (int)(tag & 7), n = wire == 1 ? 8 : wire == 5 ? 4 : 0;
            if (wire == 0) f.Num = Varint(b, ref i);
            else if (wire == 2) n = checked((int)Varint(b, ref i));
            else if (n == 0) throw new InvalidDataException();
            if (wire != 0)
            {
                if (n > b.Length - i) throw new InvalidDataException();
                f.Data = new byte[n]; Buffer.BlockCopy(b, i, f.Data, 0, n); i += n;
            }
            o.Add(f);
        }
        return o;
    }
    public static byte[] Msg(List<Field> m, int id) { foreach (var f in m) if (f.Id == id && f.Data != null) return f.Data; return new byte[0]; }
    public static long Num(List<Field> m, int id) { foreach (var f in m) if (f.Id == id && f.Data == null) return (long)f.Num; return 0; }
}
