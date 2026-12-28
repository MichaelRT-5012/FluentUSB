using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace FluentUSB.Services;

/// <summary>
/// 便携版 UIA 置顶的一次性准备：
/// 首次以管理员身份复制到 Program Files、写入 uiAccess 清单、创建并信任本机自签名证书、签名副本；
/// 之后正常启动该副本即可自动获得 UIA 令牌，不再需要管理员权限。
/// </summary>
internal static class UiaAccessService
{
    private const string SetupScript = """
param(
  [Parameter(Mandatory=$true)][string]$SourceExe,
  [Parameter(Mandatory=$true)][string]$TargetExe,
  [Parameter(Mandatory=$true)][string]$LogPath
)
$ErrorActionPreference = 'Stop'
function Write-Log([string]$msg) {
  try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $msg) -Encoding UTF8 } catch {}
}
try {
  Write-Log "开始准备 UIA 版本"
  $targetDir = Split-Path -Parent $TargetExe
  if (-not (Test-Path -LiteralPath $targetDir)) { New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }

  $sourceDir = Split-Path -Parent $SourceExe
  $isMultiFile = Test-Path -LiteralPath (Join-Path $sourceDir 'FluentUSB.dll')
  $stagingDir = Join-Path $env:TEMP ("FluentUSB-uia-" + [guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
  $stagedExe = Join-Path $stagingDir (Split-Path -Leaf $SourceExe)
  if ($isMultiFile) {
    Copy-Item -Path (Join-Path $sourceDir '*') -Destination $stagingDir -Recurse -Force
    Write-Log "检测到多文件构建，已复制整个输出目录：$sourceDir"
  } else {
    Copy-Item -LiteralPath $SourceExe -Destination $stagedExe -Force
    Write-Log "已复制单文件到临时目录：$stagedExe"
  }

  $manifest = @'
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="FluentUSB.Desktop"/>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v2">
    <security>
      <requestedPrivileges xmlns="urn:schemas-microsoft-com:asm.v3">
        <requestedExecutionLevel level="asInvoker" uiAccess="true" />
      </requestedPrivileges>
    </security>
  </trustInfo>
  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1">
    <application>
      <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}" />
    </application>
  </compatibility>
</assembly>
'@

  Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
public static class FluentUsbManifestPatcher {
  [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
  static extern IntPtr BeginUpdateResourceW(string pFileName, bool bDeleteExistingResources);
  [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
  static extern bool UpdateResourceW(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cbData);
  [DllImport("kernel32.dll", SetLastError=true)]
  static extern bool EndUpdateResourceW(IntPtr hUpdate, bool fDiscard);

  static long OverlayOffset(byte[] b) {
    int pe = BitConverter.ToInt32(b, 0x3C);
    int numSec = BitConverter.ToUInt16(b, pe + 6);
    int optSize = BitConverter.ToUInt16(b, pe + 20);
    int opt = pe + 24;
    int sizeOfHeaders = BitConverter.ToInt32(b, opt + 60);
    long end = sizeOfHeaders;
    int sec = opt + optSize;
    for (int i = 0; i < numSec; i++) {
      int s = sec + i * 40;
      int rawSize = BitConverter.ToInt32(b, s + 16);
      int rawPtr = BitConverter.ToInt32(b, s + 20);
      long e = (long)rawPtr + rawSize;
      if (e > end) end = e;
    }
    return end;
  }

  public static void PatchFile(string path, byte[] manifest) {
    byte[] orig = File.ReadAllBytes(path);
    long overlayOffset = OverlayOffset(orig);
    IntPtr h = BeginUpdateResourceW(path, false);
    if (h == IntPtr.Zero) throw new Exception("BeginUpdateResource failed: " + Marshal.GetLastWin32Error());
    bool ok = UpdateResourceW(h, new IntPtr(24), new IntPtr(1), 0, manifest, (uint)manifest.Length);
    int err = Marshal.GetLastWin32Error();
    bool end = EndUpdateResourceW(h, false);
    if (!ok) throw new Exception("UpdateResource failed: " + err);
    if (!end) throw new Exception("EndUpdateResource failed: " + Marshal.GetLastWin32Error());

    if (overlayOffset < orig.Length) {
      byte[] patched = File.ReadAllBytes(path);
      if (patched.Length > overlayOffset)
        throw new Exception("Patched PE is larger than original overlay offset");
      using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write)) {
        fs.Write(patched, 0, patched.Length);
        if (patched.Length < overlayOffset) {
          byte[] pad = new byte[overlayOffset - patched.Length];
          fs.Write(pad, 0, pad.Length);
        }
        fs.Write(orig, (int)overlayOffset, (int)(orig.Length - overlayOffset));
      }
    }
  }
}
'@

  [FluentUsbManifestPatcher]::PatchFile($stagedExe, [System.Text.Encoding]::UTF8.GetBytes($manifest))
  Write-Log "已写入 uiAccess 清单"

  $subject = 'CN=FluentUSB UIA'
  $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey } | Select-Object -First 1
  if ($null -eq $cert) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\LocalMachine\My -KeyUsage DigitalSignature -NotAfter (Get-Date).AddYears(10)
    Write-Log "已创建自签名证书：$($cert.Thumbprint)"
  } else {
    Write-Log "使用已有证书：$($cert.Thumbprint)"
  }

  $cer = Join-Path $env:TEMP ("FluentUSB-uia-" + [guid]::NewGuid().ToString('N') + ".cer")
  Export-Certificate -Cert $cert -FilePath $cer -Type CERT | Out-Null
  foreach ($store in @('Root', 'TrustedPublisher')) {
    $existing = Get-ChildItem "Cert:\LocalMachine\$store" | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
    if ($null -eq $existing) {
      Import-Certificate -FilePath $cer -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null
      Write-Log "已将证书加入 LocalMachine\$store"
    }
  }
  Remove-Item -LiteralPath $cer -Force -ErrorAction SilentlyContinue

  $sig = Set-AuthenticodeSignature -FilePath $stagedExe -Certificate $cert -HashAlgorithm SHA256
  Write-Log "签名状态：$($sig.Status)"
  if ($sig.Status -ne 'Valid') { throw "签名校验失败：$($sig.Status) $($sig.StatusMessage)" }

  if (Test-Path -LiteralPath $TargetExe) {
    $old = "$TargetExe.old"
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue }
    try { Move-Item -LiteralPath $TargetExe -Destination $old -Force } catch { Write-Log "旧版本重命名失败（可能正在运行）：$($_.Exception.Message)" }
  }

  if ($isMultiFile) {
    Copy-Item -Path (Join-Path $stagingDir '*') -Destination $targetDir -Recurse -Force
  } else {
    Copy-Item -LiteralPath $stagedExe -Destination $TargetExe -Force
  }
  Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
  Write-Log "已安装 UIA 版本：$TargetExe"
  exit 0
} catch {
  Write-Log ("失败：" + $_.Exception.Message)
  if ($stagingDir -and (Test-Path -LiteralPath $stagingDir)) {
    Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
  }
  exit 1
}
""";

    private const int TokenIntegrityLevel = 25;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustDefault = 0x0080;
    private const int SeGroupIntegrity = 0x20;
    private const int MediumIntegrityRid = 0x2000;
    private const int HighIntegrityRid = 0x3000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public SidAndAttributes Label;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetLengthSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static readonly string AppDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentUSB");

    /// <summary>当前进程是否处于高完整性级别（UIAccess 副本启动后通常为高完整性）。</summary>
    public static bool IsHighIntegrity => GetCurrentIntegrityRid() >= HighIntegrityRid;

    /// <summary>读取当前进程令牌的完整性级别 RID（中=0x2000，高=0x3000）。</summary>
    public static int GetCurrentIntegrityRid()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            return 0;

        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var size);
            if (size <= 0)
                return 0;

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _))
                    return 0;

                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero)
                    return 0;

                var count = Marshal.ReadByte(sid, 1);
                if (count == 0)
                    return 0;

                return Marshal.ReadInt32(sid, 8 + (count - 1) * 4);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>
    /// UIAccess 副本会被系统放到高完整性级别，导致资源管理器发来的 OLE 拖放被 UIPI 拦截。
    /// 在保留 TokenUIAccess 的前提下尝试把自身降到中完整性，恢复拖放与拖入动画。
    /// </summary>
    public static bool TryLowerToMediumIntegrity()
    {
        try
        {
            if (!ToastZOrderKeeper.HasUIAccessToken)
                return false;

            var rid = GetCurrentIntegrityRid();
            if (rid > 0 && rid <= MediumIntegrityRid)
                return true;

            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenAdjustDefault, out var token))
            {
                Log.Warn($"降低 UIA 进程完整性级别失败：无法打开令牌（{Marshal.GetLastWin32Error()}）");
                return false;
            }

            IntPtr sid = IntPtr.Zero;
            try
            {
                if (!ConvertStringSidToSidW("S-1-16-8192", out sid))
                {
                    Log.Warn($"降低 UIA 进程完整性级别失败：无法创建中完整性 SID（{Marshal.GetLastWin32Error()}）");
                    return false;
                }

                var label = new TokenMandatoryLabel
                {
                    Label = new SidAndAttributes { Sid = sid, Attributes = SeGroupIntegrity },
                };
                var size = Marshal.SizeOf<TokenMandatoryLabel>() + GetLengthSid(sid);
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(label, ptr, false);
                    if (!SetTokenInformation(token, TokenIntegrityLevel, ptr, size))
                    {
                        Log.Warn($"降低 UIA 进程完整性级别失败：{Marshal.GetLastWin32Error()}");
                        return false;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }

                Log.Info($"已将 UIA 进程完整性级别从 {rid} 降为中完整性，保留 UIA 令牌并恢复拖放");
                return true;
            }
            finally
            {
                if (sid != IntPtr.Zero)
                    LocalFree(sid);
                CloseHandle(token);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"降低 UIA 进程完整性级别异常：{ex.Message}");
            return false;
        }
    }

    public static string InstalledExePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FluentUSB", "FluentUSB.exe");

    public static bool InstalledCopyExists => File.Exists(InstalledExePath);

    public static bool IsCurrentInstalledCopy =>
        !string.IsNullOrEmpty(Environment.ProcessPath)
        && string.Equals(Path.GetFullPath(Environment.ProcessPath), Path.GetFullPath(InstalledExePath),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>启动已安装的 UIA 副本（普通权限启动，签名与清单位于安全目录后会自动获得 UIA 令牌）。</summary>
    public static bool StartInstalledCopy(string argumentLine = "")
    {
        if (!InstalledCopyExists)
            return false;

        try
        {
            Process.Start(new ProcessStartInfo(InstalledExePath, argumentLine)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(InstalledExePath) ?? string.Empty,
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("启动 UIA 版本失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 以管理员身份执行一次性准备脚本（会弹一次 UAC）。成功返回 true，此时可启动已安装副本并退出当前实例。
    /// </summary>
    public static async Task<bool> PrepareAsync()
    {
        var sourceExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(sourceExe))
        {
            Log.Error("UIA 准备失败：无法获取当前程序路径");
            return false;
        }

        var (success, error) = await Task.Run(() =>
        {
            var ok = RunSetupScript(sourceExe, out var message);
            return (ok, message);
        });
        if (success)
            Log.Info($"UIA 版本准备完成：{InstalledExePath}");
        else
            Log.Warn($"UIA 版本准备失败：{error}");

        return success;
    }

    /// <summary>
    /// 用新的 exe 刷新 Program Files 中的 UIA 副本：重新写入 uiAccess 清单、复用本机证书签名并覆盖安装。
    /// 会弹一次 UAC；供自动更新在 UIA 置顶模式下保持令牌有效。
    /// </summary>
    public static bool InstallSignedCopy(string sourceExePath, out string error)
    {
        error = string.Empty;

        if (!File.Exists(sourceExePath))
        {
            error = "更新包不存在，无法刷新 UIA 副本";
            return false;
        }

        var success = RunSetupScript(sourceExePath, out error);
        if (success)
            Log.Info($"UIA 副本已重新签名并更新：{InstalledExePath}");
        else
            Log.Warn($"更新 UIA 副本失败：{error}");

        return success;
    }

    /// <summary>
    /// 写入并提权运行准备脚本：暂存源 exe、写入 uiAccess 清单、复用/创建自签证书签名，
    /// 再覆盖安装到 Program Files 中的 UIA 副本路径。会弹一次 UAC。
    /// </summary>
    private static bool RunSetupScript(string sourceExe, out string error)
    {
        error = string.Empty;

        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            var scriptPath = Path.Combine(AppDataDirectory, "uia-setup.ps1");
            var logPath = Path.Combine(AppDataDirectory, "uia-setup.log");
            File.WriteAllText(scriptPath, SetupScript, new UTF8Encoding(true));
            try
            {
                if (File.Exists(logPath))
                    File.Delete(logPath);
            }
            catch (Exception)
            {
                // 旧日志删不掉不影响准备流程
            }

            var arguments =
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                $"-SourceExe \"{sourceExe}\" -TargetExe \"{InstalledExePath}\" -LogPath \"{logPath}\"";

            Process? process;
            try
            {
                process = Process.Start(new ProcessStartInfo("powershell.exe", arguments)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                error = "已取消管理员授权，UIA 副本未更新";
                Log.Warn($"用户取消以管理员身份准备 UIA 版本：{ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                error = $"申请管理员权限失败：{ex.Message}";
                Log.Warn(error);
                return false;
            }

            if (process is null)
            {
                error = "无法启动 UIA 准备进程";
                return false;
            }

            using (process)
            {
                if (!process.WaitForExit(120_000))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                        // 进程可能刚好退出
                    }

                    error = "UIA 版本准备超时";
                    return false;
                }

                var exitCode = process.ExitCode;
                var logTail = string.Empty;
                try
                {
                    if (File.Exists(logPath))
                        logTail = string.Join(" | ", File.ReadAllLines(logPath).TakeLast(6));
                }
                catch (Exception)
                {
                    // 日志读取失败不影响结果判断
                }

                if (exitCode == 0 && InstalledCopyExists)
                    return true;

                error = string.IsNullOrEmpty(logTail)
                    ? $"UIA 版本准备失败（退出码 {exitCode}）"
                    : $"UIA 版本准备失败（退出码 {exitCode}）：{logTail}";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = $"UIA 版本准备异常：{ex.Message}";
            Log.Error("UIA 版本准备异常", ex);
            return false;
        }
    }
}
