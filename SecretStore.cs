// Copyright (c) 2026 AzhC
// Licensed under the MIT license.

using System.Runtime.InteropServices;
using System.Text;

namespace HutaoCloudAutoLogon;

/// <summary>
/// 把胡桃云密码保存到 Windows 凭据管理器（控制面板 → 凭据管理器 → Windows 凭据 → 普通凭据）。
/// 凭据内容由 Windows 使用 DPAPI 按当前用户加密，只有本机上的这个 Windows 账户能够读取；
/// 本插件写入磁盘的任何文件（宿主的插件设置 JSON）都不会长期包含密码明文。
/// </summary>
internal static class SecretStore
{
    /// <summary>凭据管理器里显示的“Internet 或网络地址”。</summary>
    public const string TargetName = "HutaoCloudAutoLogon/SnapHutaoCloud.Password";

    private const string UserName = "胡桃云密码";
    private const string Comment = "Snap.Hutao.Remastered 插件「胡桃云自动登录」保存的胡桃云密码";

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumBlobSize = 5 * 512;


    public static bool Exists()
    {
        if (!CredRead(TargetName, CredTypeGeneric, 0, out nint pointer))
        {
            return false;
        }

        CredFree(pointer);
        return true;
    }

    public static string? TryGet()
    {
        if (!CredRead(TargetName, CredTypeGeneric, 0, out nint pointer))
        {
            return null;
        }

        try
        {
            CREDENTIAL credential = Marshal.PtrToStructure<CREDENTIAL>(pointer);
            if (credential.CredentialBlob == 0 || credential.CredentialBlobSize == 0)
            {
                return string.Empty;
            }

            byte[] bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public static bool TrySet(string secret)
    {
        byte[] blob = Encoding.UTF8.GetBytes(secret);
        if (blob.Length > MaximumBlobSize)
        {
            return false;
        }

        nint targetName = Marshal.StringToHGlobalUni(TargetName);
        nint userName = Marshal.StringToHGlobalUni(UserName);
        nint comment = Marshal.StringToHGlobalUni(Comment);
        nint blobPointer = Marshal.AllocHGlobal(blob.Length == 0 ? 1 : blob.Length);

        try
        {
            if (blob.Length > 0)
            {
                Marshal.Copy(blob, 0, blobPointer, blob.Length);
            }

            CREDENTIAL credential = new()
            {
                Type = CredTypeGeneric,
                TargetName = targetName,
                Comment = comment,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blob.Length == 0 ? 0 : blobPointer,
                Persist = CredPersistLocalMachine,
                UserName = userName,
            };

            return CredWrite(ref credential, 0);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(blobPointer);
            Marshal.FreeCoTaskMem(comment);
            Marshal.FreeCoTaskMem(targetName);
            Marshal.FreeCoTaskMem(userName);
            Array.Clear(blob);
        }
    }

    /// <summary>删除凭据；凭据本来就不存在时也视为成功。</summary>
    public static bool TryDelete()
    {
        if (CredDelete(TargetName, CredTypeGeneric, 0))
        {
            return true;
        }

        return Marshal.GetLastWin32Error() == ErrorNotFound;
    }

    // 与 advapi32!CREDENTIALW 的内存布局逐字段一致（x64 / x86 均按自然对齐核对）。
    [StructLayout(LayoutKind.Sequential)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string targetName, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr credential);
}
