<#
.SYNOPSIS
UI Automation smoke test for SockTuner: every section opens by its stable id and shows content.

.DESCRIPTION
Starts SockTuner (or attaches to a running one), switches Advanced mode on, then selects every section
and sub-page by its AutomationId (see src/SockTuner/Models/Sections.cs) and checks that the page has
content in the UI Automation tree. Read-only: it never presses a button that measures or changes
anything. With -CaptureDir it saves each page with PrintWindow, the window alone.

Run it in an interactive desktop session (a test VM), never on a desktop someone is using: it moves the
window's selection and focus.

.EXAMPLE
pwsh -File tools/Test-UiSmoke.ps1 -ExePath C:\SockTuner\SockTuner.exe -CaptureDir C:\SockTuner\shots
#>
param(
    [string]$ExePath,
    [string]$CaptureDir,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing

# Parent id => sub-page ids, in navigation order. Keep in step with Sections.cs and MainWindow.xaml.
$sections = [ordered]@{
    'Home'              = @()
    'Games'             = @('GamesPlay', 'GamesMatch', 'GamesRegionFilter', 'GamesPaths', 'GamesDiagnosis')
    'Optimize'          = @('Presets', 'Recommendations', 'DnsResolvers')
    'HomeNetwork'       = @('HomeDevices', 'WifiDiagnostics', 'Throughput', 'GamePortsNat', 'Interfaces')
    'TuningPlan'        = @()
    'InterruptAffinity' = @()
    'HostDiagnostics'   = @()
    'UdpQuality'        = @()
    'NetworkDetails'    = @('Adapters', 'NdisDrivers', 'RoutesDns', 'NetworkProfiles', 'NetworkBindings', 'Offloads', 'TcpSettings', 'QosPolicies', 'WinsockCatalog')
    'History'           = @()
    'ToolsReferences'   = @()
}

$root = [Windows.Automation.AutomationElement]::RootElement
$process = Get-Process SockTuner -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $process) {
    if (-not $ExePath) { throw 'SockTuner is not running; pass -ExePath.' }
    $process = Start-Process -FilePath $ExePath -PassThru
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
do {
    $window = $root.FindFirst([Windows.Automation.TreeScope]::Children,
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)))
    if (-not $window) { Start-Sleep -Milliseconds 500 }
} until ($window -or (Get-Date) -gt $deadline)
if (-not $window) { throw 'SockTuner window did not appear.' }

function Find-ById($scope, [string]$id) {
    $scope.FindFirst([Windows.Automation.TreeScope]::Descendants,
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)))
}

function Find-Tab($scope, [string]$id) {
    # Some views share their section's id as x:Name; only the TabItem is the navigation entry.
    $scope.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)),
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TabItem)))))
}

function Wait-ById($scope, [string]$id, [switch]$Tab) {
    $until = (Get-Date).AddSeconds(10)
    do { $element = if ($Tab) { Find-Tab $scope $id } else { Find-ById $scope $id }; if (-not $element) { Start-Sleep -Milliseconds 250 } } until ($element -or (Get-Date) -gt $until)
    $element
}

function Select-Item($item) {
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 600
}

function Save-Window([string]$name) {
    if (-not $CaptureDir) { return }
    if (-not ('SmokePrint' -as [type])) {
        Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System; using System.Drawing; using System.Runtime.InteropServices;
public static class SmokePrint {
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    public static void Save(IntPtr hwnd, string path) {
        RECT r; GetWindowRect(hwnd, out r);
        using (var bitmap = new Bitmap(r.Right - r.Left, r.Bottom - r.Top))
        using (var graphics = Graphics.FromImage(bitmap)) {
            var hdc = graphics.GetHdc();
            PrintWindow(hwnd, hdc, 2); // PW_RENDERFULLCONTENT
            graphics.ReleaseHdc(hdc);
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@
    }
    New-Item -ItemType Directory -Force -Path $CaptureDir | Out-Null
    [SmokePrint]::Save([IntPtr]$window.Current.NativeWindowHandle, (Join-Path $CaptureDir "$name.png"))
}

# A first run opens the welcome tour over the window; close it the way a user would.
$tourDeadline = (Get-Date).AddSeconds(5)
do { $skip = Find-ById $window 'WelcomeSkipButton'; if (-not $skip) { Start-Sleep -Milliseconds 250 } } until ($skip -or (Get-Date) -gt $tourDeadline)
if ($skip) {
    $skip.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 400
    if (Find-ById $window 'WelcomeSkipButton') { throw 'The welcome tour did not close.' }
    Write-Host 'Welcome tour shown and skipped.'
}

$advanced = Wait-ById $window 'AdvancedModeCheck'
if (-not $advanced) { throw 'Advanced mode switch not found.' }
$toggle = $advanced.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle(); Start-Sleep -Milliseconds 500 }

$failures = [Collections.Generic.List[string]]::new()
$checked = 0
function Test-Page([string]$id) {
    $item = Wait-ById $window $id -Tab
    if (-not $item) { $failures.Add("$id`: not found"); return $null }
    Select-Item $item
    # The selected TabItem exposes its page as children (PART_SelectedContentHost).
    $children = $item.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
    if ($children.Count -lt 2) { $failures.Add("$id`: page has no content") }
    $script:checked++
    $item
}

foreach ($entry in $sections.GetEnumerator()) {
    $parent = Test-Page $entry.Key
    if (-not $parent) { continue }
    if ($entry.Value.Count -eq 0) { Save-Window $entry.Key }
    foreach ($sub in $entry.Value) {
        Select-Item $parent
        if (Test-Page $sub) { Save-Window "$($entry.Key)-$sub" }
    }
}

# Preferences has no navigation entry: the gear opens it.
(Wait-ById $window 'SettingsButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep -Milliseconds 600
if (-not (Find-ById $window 'Preferences')) { $failures.Add('Preferences: the gear did not open it') } else { $checked++; Save-Window 'Preferences' }

$homeItem = Wait-ById $window 'Home' -Tab
if ($homeItem) { Select-Item $homeItem }
Write-Output "Checked $checked page(s); $($failures.Count) failure(s)."
$failures | ForEach-Object { Write-Output "FAIL $_" }
if ($failures.Count -gt 0) { exit 1 }
