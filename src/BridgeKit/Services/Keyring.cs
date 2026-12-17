using System;
using System.Runtime.InteropServices;
using System.Text;

namespace BridgeKit.Services;

/// <summary>
/// The system keyring (libsecret, which gnome-keyring serves on Linux Mint).
///
/// The saved sign-in stays encrypted on disk exactly as before. What goes into the keyring is the
/// 32-byte AES key that opens that file, so the app can open itself at launch while the vault file
/// is still useless when copied off the machine. Nothing here is required: every call reports
/// whether it worked, and the caller falls back to asking for the passphrase.
///
/// libsecret is reached through its own shared library with the non-variadic "sync" calls, so no
/// extra package, CLI tool or D-Bus library is needed on the machine.
/// </summary>
public static class Keyring
{
    public enum Outcome
    {
        Ok,
        NoLibrary,
        NoService,
        NoEntry,
        Error,
    }

    private const int ServiceFlags = 2; // SECRET_SERVICE_OPEN_SESSION (1 << 1)
    private const string AttributeApp = "bridgekit";
    private const string AttributePurpose = "vault-key";
    private const string Label = "Bridge Kit saved sign-in";

    private static readonly object Gate = new();
    private static bool _loaded;
    private static string _status = "The system keyring has not been used yet.";

    private static IntPtr _secret;
    private static IntPtr _glib;
    private static IntPtr _gobject;

    private static DSecretServiceGetSync? _getService;
    private static DSecretServiceSearchSync? _search;
    private static DSecretServiceStoreSync? _store;
    private static DSecretServiceClearSync? _clear;
    private static DSecretItemGetSecret? _itemSecret;
    private static DSecretValueNew? _valueNew;
    private static DSecretValueGetText? _valueText;
    private static DSecretValueUnref? _valueUnref;
    private static DListFree? _listFree;
    private static DHashTableNewFull? _tableNewFull;
    private static DHashTableInsert? _tableInsert;
    private static DHashTableUnref? _tableUnref;
    private static GStrdup? _strdup;
    private static GObjectUnref? _unref;
    private static IntPtr _gFree;
    private static IntPtr _gStrHash;
    private static IntPtr _gStrEqual;

    /// <summary>The last thing that happened, in words the UI can show.</summary>
    public static string Status
    {
        get { lock (Gate) return _status; }
    }

    public static string Describe(Outcome outcome) => outcome switch
    {
        Outcome.NoLibrary => "The system keyring library (libsecret) is not on this machine, so the passphrase is needed at each launch.",
        Outcome.NoService => "No keyring service answered, so the passphrase is needed at each launch.",
        Outcome.NoEntry => "No saved key for this sign-in in the system keyring yet. Type the passphrase once and it will be remembered.",
        Outcome.Error => "The system keyring could not be reached, so the passphrase is needed at each launch.",
        _ => "The saved sign-in is opened from the system keyring.",
    };

    /// <summary>The base64 vault key held in the keyring, or null. Never throws.</summary>
    public static string? TryGetKey()
    {
        lock (Gate)
        {
            if (!EnsureLoaded(out var loadOutcome))
            {
                _status = Describe(loadOutcome);
                return null;
            }

            var service = IntPtr.Zero;
            var table = IntPtr.Zero;
            var list = IntPtr.Zero;
            var item = IntPtr.Zero;
            var value = IntPtr.Zero;
            try
            {
                service = _getService!(ServiceFlags, IntPtr.Zero, IntPtr.Zero);
                if (service == IntPtr.Zero)
                {
                    _status = Describe(Outcome.NoService);
                    return null;
                }

                table = BuildAttributes();
                // SECRET_SEARCH_LOAD_SECRETS: the item arrives with its secret attached, so no
                // second round trip is needed.
                list = _search!(service, IntPtr.Zero, table, 8, IntPtr.Zero, IntPtr.Zero);
                if (list == IntPtr.Zero)
                {
                    _status = Describe(Outcome.NoEntry);
                    return null;
                }

                item = Marshal.ReadIntPtr(list);
                if (item == IntPtr.Zero)
                {
                    _status = Describe(Outcome.NoEntry);
                    return null;
                }

                value = _itemSecret!(item);
                if (value == IntPtr.Zero)
                {
                    _status = Describe(Outcome.Error);
                    return null;
                }

                var text = _valueText!(value);
                var secret = text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text);
                if (string.IsNullOrWhiteSpace(secret))
                {
                    _status = Describe(Outcome.NoEntry);
                    return null;
                }

                _status = Describe(Outcome.Ok);
                return secret.Trim();
            }
            catch (Exception ex)
            {
                _status = Describe(Outcome.Error);
                Log(ex);
                return null;
            }
            finally
            {
                // A SecretValue is a boxed type with its own unref, not a GObject.
                if (value != IntPtr.Zero) _valueUnref!(value);
                if (item != IntPtr.Zero) _unref!(item);
                if (list != IntPtr.Zero) _listFree!(list);
                if (table != IntPtr.Zero) _tableUnref!(table);
                if (service != IntPtr.Zero) _unref!(service);
            }
        }
    }

    /// <summary>Stores the base64 vault key. Returns false when no keyring is usable.</summary>
    public static bool StoreKey(string keyBase64)
    {
        if (string.IsNullOrWhiteSpace(keyBase64)) return false;

        lock (Gate)
        {
            if (!EnsureLoaded(out var loadOutcome))
            {
                _status = Describe(loadOutcome);
                return false;
            }

            var service = IntPtr.Zero;
            var table = IntPtr.Zero;
            var value = IntPtr.Zero;
            var label = IntPtr.Zero;
            try
            {
                service = _getService!(ServiceFlags, IntPtr.Zero, IntPtr.Zero);
                if (service == IntPtr.Zero)
                {
                    _status = Describe(Outcome.NoService);
                    return false;
                }

                table = BuildAttributes();
                var text = Marshal.StringToCoTaskMemUTF8(keyBase64);
                var contentType = Marshal.StringToCoTaskMemUTF8("text/plain");
                value = _valueNew!(text, (IntPtr)(-1), contentType);
                Marshal.FreeCoTaskMem(contentType);
                Marshal.FreeCoTaskMem(text);
                if (value == IntPtr.Zero)
                {
                    _status = Describe(Outcome.Error);
                    return false;
                }

                label = Marshal.StringToCoTaskMemUTF8(Label);
                var ok = _store!(service, IntPtr.Zero, table, IntPtr.Zero, label, value, IntPtr.Zero, IntPtr.Zero);
                _status = ok != 0 ? Describe(Outcome.Ok) : Describe(Outcome.Error);
                return ok != 0;
            }
            catch (Exception ex)
            {
                _status = Describe(Outcome.Error);
                Log(ex);
                return false;
            }
            finally
            {
                if (label != IntPtr.Zero) Marshal.FreeCoTaskMem(label);
                if (value != IntPtr.Zero) _valueUnref!(value);
                if (table != IntPtr.Zero) _tableUnref!(table);
                if (service != IntPtr.Zero) _unref!(service);
            }
        }
    }

    /// <summary>Removes the stored key. Safe when nothing is stored or no keyring exists.</summary>
    public static bool DeleteKey()
    {
        lock (Gate)
        {
            if (!EnsureLoaded(out _)) return false;

            var service = IntPtr.Zero;
            var table = IntPtr.Zero;
            try
            {
                service = _getService!(ServiceFlags, IntPtr.Zero, IntPtr.Zero);
                if (service == IntPtr.Zero) return false;

                table = BuildAttributes();
                return _clear!(service, IntPtr.Zero, table, IntPtr.Zero, IntPtr.Zero) != 0;
            }
            catch (Exception ex)
            {
                Log(ex);
                return false;
            }
            finally
            {
                if (table != IntPtr.Zero) _tableUnref!(table);
                if (service != IntPtr.Zero) _unref!(service);
            }
        }
    }

    private static bool EnsureLoaded(out Outcome outcome)
    {
        if (_loaded)
        {
            outcome = Outcome.Ok;
            return _getService is not null;
        }

        _loaded = true;
        try
        {
            if (!NativeLibrary.TryLoad("libsecret-1.so.0", out _secret)) _secret = IntPtr.Zero;
            if (_secret == IntPtr.Zero && !NativeLibrary.TryLoad("libsecret-1.so", out _secret)) _secret = IntPtr.Zero;
            if (!NativeLibrary.TryLoad("libglib-2.0.so.0", out _glib)) _glib = IntPtr.Zero;
            if (!NativeLibrary.TryLoad("libgobject-2.0.so.0", out _gobject)) _gobject = IntPtr.Zero;

            if (_secret == IntPtr.Zero || _glib == IntPtr.Zero || _gobject == IntPtr.Zero)
            {
                outcome = Outcome.NoLibrary;
                return false;
            }

            _getService = Bind<DSecretServiceGetSync>("secret_service_get_sync");
            _search = Bind<DSecretServiceSearchSync>("secret_service_search_sync");
            _valueUnref = Bind<DSecretValueUnref>("secret_value_unref");
            _listFree = Bind<DListFree>("g_list_free", glib: true);
            _store = Bind<DSecretServiceStoreSync>("secret_service_store_sync");
            _clear = Bind<DSecretServiceClearSync>("secret_service_clear_sync");
            _itemSecret = Bind<DSecretItemGetSecret>("secret_item_get_secret");
            _valueNew = Bind<DSecretValueNew>("secret_value_new");
            _valueText = Bind<DSecretValueGetText>("secret_value_get_text");
            _tableNewFull = Bind<DHashTableNewFull>("g_hash_table_new_full", glib: true);
            _tableInsert = Bind<DHashTableInsert>("g_hash_table_insert", glib: true);
            _tableUnref = Bind<DHashTableUnref>("g_hash_table_unref", glib: true);
            _strdup = Bind<GStrdup>("g_strdup", glib: true);
            _unref = Bind<GObjectUnref>("g_object_unref", gobject: true);
            _gFree = NativeLibrary.GetExport(_glib, "g_free");
            _gStrHash = NativeLibrary.GetExport(_glib, "g_str_hash");
            _gStrEqual = NativeLibrary.GetExport(_glib, "g_str_equal");

            if (_getService is null || _search is null || _store is null || _clear is null || _itemSecret is null ||
                _valueNew is null || _valueText is null || _valueUnref is null || _listFree is null ||
                _tableNewFull is null || _tableInsert is null ||
                _tableUnref is null || _strdup is null || _unref is null)
            {
                _getService = null;
                outcome = Outcome.NoLibrary;
                return false;
            }

            outcome = Outcome.Ok;
            return true;
        }
        catch (Exception ex)
        {
            Log(ex);
            _getService = null;
            outcome = Outcome.NoLibrary;
            return false;
        }
    }

    private static T? Bind<T>(string name, bool glib = false, bool gobject = false) where T : Delegate
    {
        var library = gobject ? _gobject : glib ? _glib : _secret;
        if (library == IntPtr.Zero) return null;
        if (!NativeLibrary.TryGetExport(library, name, out var address)) return null;
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static IntPtr BuildAttributes()
    {
        var table = _tableNewFull!(_gStrHash, _gStrEqual, _gFree, _gFree);
        AddAttribute(table, "application", AttributeApp);
        AddAttribute(table, "purpose", AttributePurpose);
        return table;
    }

    private static void AddAttribute(IntPtr table, string key, string value)
    {
        var k = Marshal.StringToCoTaskMemUTF8(key);
        var v = Marshal.StringToCoTaskMemUTF8(value);
        _tableInsert!(table, _strdup!(k), _strdup!(v));
        Marshal.FreeCoTaskMem(k);
        Marshal.FreeCoTaskMem(v);
    }

    private static void Log(Exception ex)
    {
        try
        {
            var path = System.IO.Path.Combine(SettingsStore.ConfigDir, "keyring.log");
            System.IO.Directory.CreateDirectory(SettingsStore.ConfigDir);
            System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {ex.GetType().Name}: {ex.Message}\n");
        }
        catch
        {
            // Diagnostics only.
        }
    }

    public static string Base64(byte[] key) => Convert.ToBase64String(key);

    public static byte[]? FromBase64(string text)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch
        {
            return null;
        }
    }

    public static string Utf8(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DSecretServiceGetSync(int flags, IntPtr cancellable, IntPtr error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DSecretServiceSearchSync(IntPtr service, IntPtr schema, IntPtr attributes, int flags,
        IntPtr cancellable, IntPtr error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DSecretValueUnref(IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DListFree(IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DSecretServiceStoreSync(IntPtr service, IntPtr schema, IntPtr attributes, IntPtr collection,
        IntPtr label, IntPtr value, IntPtr cancellable, IntPtr error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DSecretServiceClearSync(IntPtr service, IntPtr schema, IntPtr attributes, IntPtr cancellable, IntPtr error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DSecretItemGetSecret(IntPtr item);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DSecretValueNew(IntPtr text, IntPtr length, IntPtr contentType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DSecretValueGetText(IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DHashTableNewFull(IntPtr hash, IntPtr equal, IntPtr keyDestroy, IntPtr valueDestroy);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DHashTableInsert(IntPtr table, IntPtr key, IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DHashTableUnref(IntPtr table);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GStrdup(IntPtr text);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GObjectUnref(IntPtr obj);
}
