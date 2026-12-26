[CmdletBinding()]
param(
    [string]$PackageDirectory,
    [string]$ScheduledTaskName,
    [switch]$LaunchApplication
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($PackageDirectory)) {
    $bundledPackage = Join-Path $PSScriptRoot 'package'
    if (Test-Path -LiteralPath (Join-Path $bundledPackage 'VirtualAudioDriver.inf')) {
        $PackageDirectory = $bundledPackage
    }
    else {
        $PackageDirectory = Join-Path $PSScriptRoot 'x64\Release\package'
    }
}
$resultPath = Join-Path $env:TEMP 'DLNACast-VirtualSpeaker-install.log'
Start-Transcript -Path $resultPath -Force | Out-Null
trap {
    Write-Error $_
    Stop-Transcript | Out-Null
    exit 1
}

$principal = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argumentItems = [Collections.Generic.List[string]]@(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', ('"{0}"' -f $PSCommandPath),
        '-PackageDirectory', ('"{0}"' -f $PackageDirectory)
    )
    if (-not [string]::IsNullOrWhiteSpace($ScheduledTaskName)) {
        $argumentItems.Add('-ScheduledTaskName')
        $argumentItems.Add(('"{0}"' -f $ScheduledTaskName))
    }
    if ($LaunchApplication) {
        $argumentItems.Add('-LaunchApplication')
    }
    $arguments = $argumentItems -join ' '
    Stop-Transcript | Out-Null
    $process = Start-Process powershell.exe -ArgumentList $arguments -Verb RunAs `
        -WindowStyle Hidden -Wait -PassThru
    if (Test-Path -LiteralPath $resultPath) {
        Get-Content -LiteralPath $resultPath -Tail 80
    }
    exit $process.ExitCode
}

$package = [IO.Path]::GetFullPath($PackageDirectory)
$inf = Join-Path $package 'VirtualAudioDriver.inf'
if (-not (Test-Path -LiteralPath $inf)) {
    throw "The built driver INF was not found at $inf. Run Build-VirtualSpeaker.ps1 first."
}

$catalog = Join-Path $package 'dlnacastvirtualspeaker.cat'
if (-not (Test-Path -LiteralPath $catalog)) {
    throw "The built driver catalog was not found at $catalog. Run Build-VirtualSpeaker.ps1 first."
}

# TESTSIGNING permits test-signed kernel binaries, but Windows still requires the
# package signer to be trusted when PnP stages the catalog. Import only the
# self-signed WDK test certificate that signed this package.
$signature = Get-AuthenticodeSignature -LiteralPath $catalog
$certificate = $signature.SignerCertificate
$certificateName = if ($null -ne $certificate) {
    $certificate.GetNameInfo(
        [Security.Cryptography.X509Certificates.X509NameType]::SimpleName,
        $false)
}
if ($null -eq $certificate -or
    $certificateName -notlike 'WDKTestCert *' -or
    $certificate.Subject -ne $certificate.Issuer) {
    throw 'The driver catalog is not signed by the expected self-signed WDK test certificate.'
}

$certificatePath = Join-Path $env:TEMP 'DLNACast-VirtualSpeaker-test-certificate.cer'
try {
    [IO.File]::WriteAllBytes(
        $certificatePath,
        $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))

    foreach ($storeName in @('Root', 'TrustedPublisher')) {
        $installedCertificate = Get-ChildItem "Cert:\LocalMachine\$storeName" |
            Where-Object Thumbprint -EQ $certificate.Thumbprint |
            Select-Object -First 1
        if ($null -eq $installedCertificate) {
            Import-Certificate -FilePath $certificatePath `
                -CertStoreLocation "Cert:\LocalMachine\$storeName" | Out-Null
            Write-Host "Trusted WDK test certificate in LocalMachine\$storeName."
        }
    }
}
finally {
    Remove-Item -LiteralPath $certificatePath -Force -ErrorAction SilentlyContinue
}

$bootOptions = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control' `
    -Name SystemStartOptions -ErrorAction SilentlyContinue).SystemStartOptions
$restartRequired = $bootOptions -notmatch '(^|\s)TESTSIGNING(\s|$)'
if ($restartRequired) {
    try {
        if (Confirm-SecureBootUEFI) {
            throw 'Secure Boot is enabled. Disable it before enabling Windows test-signing.'
        }
    }
    catch [System.PlatformNotSupportedException] {
        # Legacy BIOS has no Secure Boot state to check.
    }

    $bitLocker = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction SilentlyContinue
    if ($null -ne $bitLocker -and $bitLocker.ProtectionStatus -eq 'On') {
        throw 'BitLocker protection is active. Suspend protection before changing test-signing boot policy.'
    }

    & bcdedit /set testsigning on
    if ($LASTEXITCODE -ne 0) {
        throw 'Windows refused to enable test-signing. Check Secure Boot and BitLocker policy.'
    }

}

function Install-RootVirtualSpeakerDevice {
    param(
        [Parameter(Mandatory = $true)]
        [string]$InfPath,
        [Parameter(Mandatory = $true)]
        [string]$HardwareId
    )

    if (-not ('DLNACast.NativeDriverInstaller' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DLNACast
{
    public static class NativeDriverInstaller
    {
        private const uint DICD_GENERATE_ID = 0x00000001;
        private const uint SPDRP_HARDWAREID = 0x00000001;
        private const uint DIF_REGISTERDEVICE = 0x00000019;
        private const uint INSTALLFLAG_FORCE = 0x00000001;
        private const int ERROR_NO_SUCH_DEVINST = unchecked((int)0xE000020B);
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetINFClassW(
            string infName,
            out Guid classGuid,
            StringBuilder className,
            uint classNameSize,
            out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiCreateDeviceInfoList(
            ref Guid classGuid,
            IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiCreateDeviceInfoW(
            IntPtr deviceInfoSet,
            string deviceName,
            ref Guid classGuid,
            string deviceDescription,
            IntPtr hwndParent,
            uint creationFlags,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiSetDeviceRegistryPropertyW(
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData,
            uint property,
            byte[] propertyBuffer,
            uint propertyBufferSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiCallClassInstaller(
            uint installFunction,
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateDriverForPlugAndPlayDevicesW(
            IntPtr hwndParent,
            string hardwareId,
            string fullInfPath,
            uint installFlags,
            [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

        public static bool InstallOrUpdate(string infPath, string hardwareId)
        {
            bool rebootRequired;
            if (UpdateDriverForPlugAndPlayDevicesW(
                IntPtr.Zero,
                hardwareId,
                infPath,
                INSTALLFLAG_FORCE,
                out rebootRequired))
            {
                return rebootRequired;
            }

            int updateError = Marshal.GetLastWin32Error();
            if (updateError != ERROR_NO_SUCH_DEVINST)
            {
                throw new Win32Exception(updateError, "UpdateDriverForPlugAndPlayDevicesW failed with error 0x" + updateError.ToString("X"));
            }

            Guid classGuid;
            var className = new StringBuilder(64);
            uint requiredSize;
            if (!SetupDiGetINFClassW(infPath, out classGuid, className, (uint)className.Capacity, out requiredSize))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "SetupDiGetINFClassW failed with error 0x" + err.ToString("X"));
            }

            IntPtr deviceInfoSet = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
            if (deviceInfoSet == INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "SetupDiCreateDeviceInfoList failed with error 0x" + err.ToString("X"));
            }

            try
            {
                var deviceInfoData = new SP_DEVINFO_DATA();
                deviceInfoData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                string deviceName = className.Length > 0 ? className.ToString() : "MEDIA";
                if (!SetupDiCreateDeviceInfoW(
                    deviceInfoSet,
                    deviceName,
                    ref classGuid,
                    null,
                    IntPtr.Zero,
                    DICD_GENERATE_ID,
                    ref deviceInfoData))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "SetupDiCreateDeviceInfoW failed with error 0x" + err.ToString("X"));
                }

                byte[] multiSzHardwareId = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
                if (!SetupDiSetDeviceRegistryPropertyW(
                    deviceInfoSet,
                    ref deviceInfoData,
                    SPDRP_HARDWAREID,
                    multiSzHardwareId,
                    (uint)multiSzHardwareId.Length))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "SetupDiSetDeviceRegistryPropertyW(SPDRP_HARDWAREID) failed with error 0x" + err.ToString("X"));
                }

                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, deviceInfoSet, ref deviceInfoData))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "SetupDiCallClassInstaller(DIF_REGISTERDEVICE) failed with error 0x" + err.ToString("X"));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            if (!UpdateDriverForPlugAndPlayDevicesW(
                IntPtr.Zero,
                hardwareId,
                infPath,
                INSTALLFLAG_FORCE,
                out rebootRequired))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "UpdateDriverForPlugAndPlayDevicesW (after register) failed with error 0x" + err.ToString("X"));
            }

            return rebootRequired;
        }
    }
}
'@
    }

    return [DLNACast.NativeDriverInstaller]::InstallOrUpdate($InfPath, $HardwareId)
}

$pnpRebootRequired = Install-RootVirtualSpeakerDevice -InfPath $inf -HardwareId 'ROOT\DLNACastVirtualSpeaker'
if ($pnpRebootRequired) {
    $restartRequired = $true
}

if ($restartRequired) {
    Write-Host 'The driver package is staged and test-signing is enabled. Restart Windows to load the virtual speaker.'
    Stop-Transcript | Out-Null
    exit 3010
}

Start-Sleep -Seconds 2
$device = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object FriendlyName -Like '*DLNA Cast Virtual Speaker*' |
    Select-Object -First 1
if ($null -eq $device -or $device.Status -ne 'OK') {
    throw 'The driver was installed, but the DLNA Cast virtual speaker is not ready.'
}

Write-Host "Installed: $($device.FriendlyName) ($($device.InstanceId))"

if (-not [string]::IsNullOrWhiteSpace($ScheduledTaskName)) {
    Unregister-ScheduledTask -TaskName $ScheduledTaskName -Confirm:$false -ErrorAction SilentlyContinue
}

if ($LaunchApplication) {
    $application = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot `
        '..\..\src\DLNACast.App\bin\Release\net10.0-windows10.0.26100.0\win-x64\DLNACast.App.exe'))
    if (Test-Path -LiteralPath $application) {
        Start-Process -FilePath $application
    }
}

Stop-Transcript | Out-Null
