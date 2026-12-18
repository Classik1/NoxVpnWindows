using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using Nox.Domain;

namespace Nox.Infrastructure;

internal sealed record ProxySettings(uint Flags, string? Server, string? Bypass, string? PacUrl);
internal sealed record ProxyLeaseRecord(Guid Id, int OwnerPid, long OwnerStartUtcTicks,
    ProxySettings Before, ProxySettings Applied);
internal interface IProxySettingsAccessor
{
    ProxySettings Read();
    void Write(ProxySettings settings);
}
internal interface IProxyJournal
{
    ProxyLeaseRecord? Load();
    void Save(ProxyLeaseRecord record);
    void Delete();
}

/// <summary>Per-user WinINET lease: restore only if these are still our settings.</summary>
public sealed class WindowsSystemProxy
{
    private readonly IProxySettingsAccessor settings;
    private readonly IProxyJournal journal;
    private readonly Action<int, long>? startWatchdog;
    private readonly Func<int, long, bool> ownerAlive;
    private ProxyLeaseRecord? owned;

    public WindowsSystemProxy(Action<int, long>? startWatchdog = null)
        : this(new WinInetProxySettings(), new DpapiProxyJournal(), IsOwnerAlive, startWatchdog) { }
    internal WindowsSystemProxy(IProxySettingsAccessor settings, IProxyJournal journal,
        Func<int, long, bool> ownerAlive, Action<int, long>? startWatchdog = null)
    {
        this.settings = settings; this.journal = journal;
        this.ownerAlive = ownerAlive; this.startWatchdog = startWatchdog;
    }
    public void RecoverIfOrphaned()
    {
        var record = journal.Load();
        if (record is null || ownerAlive(record.OwnerPid, record.OwnerStartUtcTicks)) return;
        RestoreRecord(record);
    }
    public void Enable(int port)
    {
        if (port is < 1 or > 65535) throw new NoxException("Некорректный порт системного прокси.");
        RecoverIfOrphaned();
        if (owned is not null || journal.Load() is not null)
            throw new NoxException("Системным прокси уже управляет другая сессия NOX.");
        using var process = Process.GetCurrentProcess();
        var before = settings.Read();
        var applied = new ProxySettings(3, $"http=127.0.0.1:{port};https=127.0.0.1:{port}",
            "<local>;localhost;127.*;[::1]", null);
        var record = new ProxyLeaseRecord(Guid.NewGuid(), process.Id, process.StartTime.ToUniversalTime().Ticks, before, applied);
        journal.Save(record); // Durable backup before changing Windows, including PAC/autodetect flags.
        owned = record;
        try
        {
            startWatchdog?.Invoke(owned.OwnerPid, owned.OwnerStartUtcTicks);
            settings.Write(applied);
        }
        catch
        {
            Restore();
            throw;
        }
    }
    public void Restore()
    {
        if (owned is null) return;
        var record = journal.Load();
        if (record?.Id != owned.Id)
            throw new NoxException("Журнал системного прокси изменён. Настройки Windows не перезаписаны.");
        RestoreRecord(record);
        owned = null;
    }
    private void RestoreRecord(ProxyLeaseRecord record)
    {
        // Respect changes the user/another proxy app made while NOX was running.
        if (Matches(settings.Read(), record.Applied)) settings.Write(record.Before);
        journal.Delete();
    }
    private static bool Matches(ProxySettings a, ProxySettings b)
    {
        static string Value(string? text) => text ?? "";
        return (a.Flags & 15) == (b.Flags & 15) &&
            string.Equals(Value(a.Server), Value(b.Server), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Value(a.Bypass), Value(b.Bypass), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Value(a.PacUrl), Value(b.PacUrl), StringComparison.Ordinal);
    }
    private static bool IsOwnerAlive(int pid, long started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch { return true; } // Inaccessible live owner: never steal its lease.
    }
    public static async Task WatchOwnerAsync(int pid, long started)
    {
        if (pid <= 0 || started <= 0) return;
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToUniversalTime().Ticks != started) return;
            await parent.WaitForExitAsync();
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        new WindowsSystemProxy().RecoverIfOrphaned();
    }
}

internal sealed class DpapiProxyJournal : IProxyJournal
{
    private readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NOX VPN", "system-proxy.dpapi");
    public ProxyLeaseRecord? Load()
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 65_536) throw new NoxException("Журнал восстановления прокси повреждён.");
        var clear = ProtectedStateStore.Protect(File.ReadAllBytes(path), false);
        try { return JsonSerializer.Deserialize<ProxyLeaseRecord>(clear) ?? throw new NoxException("Журнал прокси пуст."); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
    public void Save(ProxyLeaseRecord record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var clear = JsonSerializer.SerializeToUtf8Bytes(record);
        try
        {
            File.WriteAllBytes(temporary, ProtectedStateStore.Protect(clear, true));
            File.Move(temporary, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
    public void Delete() => File.Delete(path);
}

internal sealed class WinInetProxySettings : IProxySettingsAccessor
{
    // INTERNET_PER_CONN_OPTION union is pointer/FILETIME-sized; shipped target is Windows x64.
    [StructLayout(LayoutKind.Sequential)] private struct Option { public uint Id; public IntPtr Value; }
    [StructLayout(LayoutKind.Sequential)] private struct OptionList
    {
        public uint Size;
        public IntPtr Connection;
        public uint Count, Error;
        public IntPtr Options;
    }
    public ProxySettings Read()
    {
        var list = CreateList();
        try
        {
            var size = list.Size;
            if (!InternetQueryOption(IntPtr.Zero, 75, ref list, ref size)) throw Failure();
            var values = Enumerable.Range(0, 4)
                .Select(i => Marshal.PtrToStructure<Option>(list.Options + i * Marshal.SizeOf<Option>())).ToArray();
            return new((uint)values[0].Value.ToInt64(), Text(values[1]), Text(values[2]), Text(values[3]));
        }
        finally
        {
            for (var i = 1; i < 4; i++)
            {
                var option = Marshal.PtrToStructure<Option>(list.Options + i * Marshal.SizeOf<Option>());
                if (option.Value != IntPtr.Zero) GlobalFree(option.Value);
            }
            Marshal.FreeHGlobal(list.Options);
        }
    }
    public void Write(ProxySettings settings)
    {
        using var policy = Registry.LocalMachine.OpenSubKey(@"Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings");
        if (policy?.GetValue("ProxySettingsPerUser") is int perUser && perUser == 0)
            throw new NoxException("Системный прокси управляется политикой компьютера. NOX не будет менять общие настройки.");
        var list = CreateList();
        try
        {
            var values = new[] { new IntPtr(settings.Flags), String(settings.Server), String(settings.Bypass), String(settings.PacUrl) };
            for (var i = 0; i < 4; i++)
                Marshal.StructureToPtr(new Option { Id = (uint)i + 1, Value = values[i] },
                    list.Options + i * Marshal.SizeOf<Option>(), false);
            if (!InternetSetConnectionOption(IntPtr.Zero, 75, ref list, list.Size)) throw Failure();
            if (!InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0) ||
                !InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0)) throw Failure();
        }
        finally
        {
            for (var i = 1; i < 4; i++)
            {
                var option = Marshal.PtrToStructure<Option>(list.Options + i * Marshal.SizeOf<Option>());
                if (option.Value != IntPtr.Zero) Marshal.FreeHGlobal(option.Value);
            }
            Marshal.FreeHGlobal(list.Options);
        }
    }
    private static OptionList CreateList()
    {
        var size = Marshal.SizeOf<Option>();
        var pointer = Marshal.AllocHGlobal(size * 4);
        for (var i = 0; i < 4; i++)
            Marshal.StructureToPtr(new Option { Id = (uint)i + 1 }, pointer + i * size, false);
        return new() { Size = (uint)Marshal.SizeOf<OptionList>(), Count = 4, Options = pointer };
    }
    private static string? Text(Option value) => value.Value == IntPtr.Zero ? null : Marshal.PtrToStringUni(value.Value);
    private static IntPtr String(string? value) => Marshal.StringToHGlobalUni(value ?? "");
    private static NoxException Failure() => new($"Windows не применила настройки прокси (код {Marshal.GetLastWin32Error()}).");
    [DllImport("wininet.dll", EntryPoint = "InternetQueryOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetQueryOption(IntPtr internet, uint option, ref OptionList buffer, ref uint size);
    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetConnectionOption(IntPtr internet, uint option, ref OptionList buffer, uint size);
    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr internet, uint option, IntPtr buffer, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr pointer);
}
