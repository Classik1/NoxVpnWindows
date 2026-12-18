using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Nox.Domain;

namespace Nox.Infrastructure;

/// <summary>Windows DPAPI, CurrentUser. No plaintext config/session cache or secret logs.</summary>
public sealed class ProtectedStateStore(string path) : IStateStore
{
    private readonly SemaphoreSlim mutex = new(1, 1);
    private const int Limit = 8 * 1024 * 1024;
    public async Task<SavedState> LoadAsync(CancellationToken cancellation)
    {
        await mutex.WaitAsync(cancellation);
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (!File.Exists(path)) return SavedState.Empty;
            if (new FileInfo(path).Length > Limit) throw new NoxException("Файл профилей повреждён.");
            var encrypted = await File.ReadAllBytesAsync(path, cancellation);
            var clear = Protect(encrypted, false);
            try { return JsonSerializer.Deserialize<SavedState>(clear) ?? SavedState.Empty; }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (OperationCanceledException) { throw; }
        catch { throw new NoxException("Не удалось открыть хранилище. Старый файл не изменён."); }
        finally { mutex.Release(); }
    }
    public async Task SaveAsync(SavedState state, CancellationToken cancellation)
    {
        await mutex.WaitAsync(cancellation);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var clear = JsonSerializer.SerializeToUtf8Bytes(state);
            byte[] encrypted;
            try { encrypted = Protect(clear, true); }
            finally { CryptographicOperations.ZeroMemory(clear); }
            await File.WriteAllBytesAsync(temporary, encrypted, cancellation);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            mutex.Release();
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    internal static byte[] Protect(byte[] input, bool encrypt)
    {
        var source = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length);
            var ok = encrypt
                ? CryptProtectData(ref source, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException();
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            for (var i = 0; i < input.Length; i++) Marshal.WriteByte(source.Data, i, 0);
            Marshal.FreeHGlobal(source.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
}
