using System;
using System.Runtime.InteropServices;
using System.Text;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host.Shields;

// P/Invoke over noire_adblock.dll, a C ABI on Brave's adblock-rust engine (Native/adblock).
internal static unsafe class NativeAdblock
{
    private const string Library = "noire_adblock";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint nab_filterset_new();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern uint nab_filterset_add(nint set, byte* list);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint nab_engine_new(nint set);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern bool nab_engine_use_resources(nint engine, byte* json);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern bool nab_engine_match(nint engine, byte* url, byte* source, byte* type, bool* important);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte* nab_engine_cosmetic(nint engine, byte* url);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte* nab_engine_class_id_selectors(nint engine, byte* classes, byte* ids, byte* exceptions);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte* nab_engine_serialize(nint engine, nuint* length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint nab_engine_deserialize(byte* bytes, nuint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void nab_bytes_free(byte* bytes, nuint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void nab_string_free(byte* s);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void nab_engine_free(nint engine);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern byte* nab_version();

    public static bool IsAvailable
    {
        get
        {
            try
            {
                var v = nab_version();
                var text = Read(v);
                nab_string_free(v);
                return text.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public static string Version()
    {
        var v = nab_version();
        var text = Read(v);
        nab_string_free(v);
        return text;
    }

    private static string Read(byte* s)
    {
        if (s == null)
            return string.Empty;

        var length = 0;
        while (s[length] != 0)
            length++;
        return Encoding.UTF8.GetString(s, length);
    }

    private static byte[] Z(string s)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, bytes, 0);
        return bytes;
    }

    // Builds an engine from lists, or restores one from its serialized bytes. Thread-safe queries.
    public sealed class Engine : IDisposable
    {
        private nint handle;

        private Engine(nint handle)
        {
            this.handle = handle;
        }

        public static Engine Build(System.Collections.Generic.IEnumerable<string> lists, string? resourcesJson)
        {
            var set = nab_filterset_new();
            foreach (var list in lists)
            {
                fixed (byte* p = Z(list))
                    nab_filterset_add(set, p);
            }

            var engine = nab_engine_new(set);
            if (engine == 0)
                throw new InvalidOperationException("the adblock engine could not be built");

            if (!string.IsNullOrEmpty(resourcesJson))
            {
                fixed (byte* p = Z(resourcesJson))
                {
                    if (!nab_engine_use_resources(engine, p))
                        HostLog.Warn("adblock resources rejected by the engine");
                }
            }

            return new Engine(engine);
        }

        public static Engine? Restore(byte[] bytes)
        {
            fixed (byte* p = bytes)
            {
                var engine = nab_engine_deserialize(p, (nuint)bytes.Length);
                return engine == 0 ? null : new Engine(engine);
            }
        }

        public byte[] Serialize()
        {
            nuint length;
            var bytes = nab_engine_serialize(handle, &length);
            if (bytes == null)
                return Array.Empty<byte>();

            var result = new byte[(int)length];
            Marshal.Copy((nint)bytes, result, 0, result.Length);
            nab_bytes_free(bytes, length);
            return result;
        }

        public void UseResources(string json)
        {
            fixed (byte* p = Z(json))
                nab_engine_use_resources(handle, p);
        }

        public bool ShouldBlock(string url, string sourceUrl, string type, out bool important)
        {
            bool imp;
            fixed (byte* u = Z(url))
            fixed (byte* s = Z(sourceUrl))
            fixed (byte* t = Z(type))
            {
                var blocked = nab_engine_match(handle, u, s, t, &imp);
                important = imp;
                return blocked;
            }
        }

        public string Cosmetic(string url)
        {
            fixed (byte* u = Z(url))
            {
                var s = nab_engine_cosmetic(handle, u);
                var text = Read(s);
                nab_string_free(s);
                return text;
            }
        }

        public string ClassIdSelectors(string classesJson, string idsJson, string exceptionsJson)
        {
            fixed (byte* c = Z(classesJson))
            fixed (byte* i = Z(idsJson))
            fixed (byte* e = Z(exceptionsJson))
            {
                var s = nab_engine_class_id_selectors(handle, c, i, e);
                var text = Read(s);
                nab_string_free(s);
                return text;
            }
        }

        public void Dispose()
        {
            if (handle == 0)
                return;

            nab_engine_free(handle);
            handle = 0;
        }
    }
}
