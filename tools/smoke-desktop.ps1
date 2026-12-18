param([string]$Executable = '')
$ErrorActionPreference = 'Stop'
if (-not $Executable) {
    [xml]$props = Get-Content (Join-Path $PSScriptRoot '..\Directory.Build.props')
    $version = [string]$props.Project.PropertyGroup.Version
    $Executable = Join-Path $PSScriptRoot "..\artifacts\publish\win-x64-$version\NoxVpn.exe"
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this smoke test from an elevated PowerShell so UI Automation can access NOX.'
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -ReferencedAssemblies @(
    [System.Windows.Automation.AutomationElement].Assembly.Location,
    [System.Windows.Automation.AutomationEventArgs].Assembly.Location, 'WindowsBase'
) -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;
public sealed class NoxWindowWatch : IDisposable {
    readonly AutoResetEvent changed = new AutoResetEvent(false);
    readonly ConcurrentDictionary<int,string> opened = new ConcurrentDictionary<int,string>();
    readonly AutomationEventHandler handler;
    public NoxWindowWatch() {
        handler = (sender,e) => {
            try {
                var element=(AutomationElement)sender;
                opened[element.Current.ProcessId]=element.Current.Name;
                changed.Set();
            } catch {}
        };
        Automation.AddAutomationEventHandler(WindowPattern.WindowOpenedEvent,
            AutomationElement.RootElement, TreeScope.Subtree, handler);
    }
    public string Wait(int pid, int milliseconds) {
        var clock=Stopwatch.StartNew(); string title;
        while (!opened.TryGetValue(pid,out title)) {
            var left=milliseconds-(int)clock.ElapsedMilliseconds;
            if(left<=0 || !changed.WaitOne(left))
                throw new TimeoutException("No window-open event from NOX");
        }
        return title;
    }
    public void Dispose() {
        Automation.RemoveAutomationEventHandler(WindowPattern.WindowOpenedEvent,
            AutomationElement.RootElement,handler);
        changed.Dispose();
    }
}
'@
$Executable = (Resolve-Path $Executable).Path
$watch = New-Object NoxWindowWatch
$process = $null
try {
    $process = Start-Process -FilePath $Executable -WorkingDirectory (Split-Path $Executable) -PassThru
    $title = $watch.Wait($process.Id, 15000)
    if ($title -ne 'NOX VPN') { throw "Unexpected window: $title. Close any existing NOX instance first." }
    $process.Refresh()
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    foreach ($cycle in 1..6) {
        foreach ($id in @('ConnectionTab', 'ServersTab', 'SettingsTab', 'ProfileTab')) {
            $condition = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
            $button = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($null -eq $button -or -not $button.Current.IsEnabled) { throw "Navigation unavailable: $id" }
            $invoke = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $invoke.Invoke()
        }
    }
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'ProfileHeading')
    $heading = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $heading -or $heading.Current.IsOffscreen) { throw 'Final profile page is not visible' }
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'ExitApplication')
    $exitButton = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $exitButton) { throw 'Explicit exit action unavailable' }
    $exitButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    if (-not $process.WaitForExit(15000)) { throw 'Application cleanup timed out' }
    if ($process.ExitCode -ne 0) { throw "Application exit code: $($process.ExitCode)" }
    Write-Output 'PASS: self-contained NOX opened, switched tabs 24 times and closed normally. No VPN action requested.'
} finally {
    # Only the process created by this smoke test; never touch other NOX/core instances.
    if ($null -ne $process) {
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
    $watch.Dispose()
}
