<#
.SYNOPSIS
  Checks on a CI runner that the installed Store package writes to the real AppData and HKCU (issues #455, #491).
.DESCRIPTION
  Without unvirtualizedResources Windows puts what a packaged app creates directly in Roaming or Local into the
  package's private store. This drives the installed app as a user would (F5, F7, rename, the editor, an archive, commands
  in the console) and looks from outside the package where everything landed. The app's settings are put in the private
  store first, as on a fresh Store install. Only for a throwaway machine: it writes to the user's AppData and HKCU.
#>
param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'Only for a CI runner.' }
Import-Module Appx -UseWindowsPowerShell -WarningAction SilentlyContinue
Add-Type -AssemblyName System.Drawing, System.Windows.Forms, System.IO.Compression.FileSystem
$Out = (New-Item -ItemType Directory -Force $Out).FullName
$ui = "$PSScriptRoot\..\ui\uitool.ps1"
$roaming = $env:APPDATA; $local = $env:LOCALAPPDATA
$installed = Get-AppxPackage -Name $Name
$private = "$local\Packages\$($installed.PackageFamilyName)\LocalCache"

# The starting point.
$target = "$roaming\HabiProbe"
$source = "$env:RUNNER_TEMP\src"
New-Item -ItemType Directory -Force "$target\deep\er", "$source\tree\sub", "$source\zip", "$local\Programs", "$roaming\Microsoft",
    "$private\Roaming\HabilisTerminal", "$private\Local\VoronkovLabs\HabilisTerminal" | Out-Null
Set-Content "$source\panel-copy.txt" panel
Set-Content "$source\root-file.txt" root
Set-Content "$source\tree\sub\t.txt" tree
Set-Content "$source\zip\from-archive.txt" zip
[IO.Compression.ZipFile]::CreateFromDirectory("$source\zip", "$source\pack.zip")
Set-Content "$target\existing.txt" before
Set-Content "$target\to-delete.txt" x
Set-Content "$roaming\habi-edit.txt" before
Set-Content "$roaming\habi-rename.txt" rename
New-Item HKCU:\Software\HabiProbe -Force | Out-Null
@{ 'api.control' = 'trusted' } | ConvertTo-Json | Set-Content "$private\Roaming\HabilisTerminal\settings.json"
@{ left = @{ path = $source }; right = @{ path = $target }; activePanel = 'Left' } | ConvertTo-Json | Set-Content "$private\Local\VoronkovLabs\HabilisTerminal\state.json"

# What the console runs: PowerShell itself, then programs it starts.
$inConsole = "$env:RUNNER_TEMP\in-console.ps1"
Set-Content $inConsole @'
Set-Content "$env:APPDATA\habi-pwsh.txt" pwsh
New-Item -ItemType Directory "$env:LOCALAPPDATA\HabiPwshFolder" -Force | Out-Null
Set-Content "$env:APPDATA\HabiProbe\existing.txt" after
Remove-Item "$env:APPDATA\HabiProbe\to-delete.txt"
Set-ItemProperty HKCU:\Software\HabiProbe pwsh 1
New-Item HKCU:\Software\HabiProbePwsh -Force | Out-Null
cmd /c 'echo cmd> "%APPDATA%\habi-cmd.txt" & mkdir "%LOCALAPPDATA%\HabiCmdFolder"'
reg add HKCU\Software\HabiProbe /v reg /d 1 /f
'done'
'@

# The first-run page and the Start menu of a new Windows 11 cover the window.
function Clear-Screen {
    Get-Process WWAHost, CloudExperienceHost*, UserOOBEBroker, StartMenuExperienceHost, SearchHost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
Clear-Screen
Start-Process "shell:AppsFolder\$($installed.PackageFamilyName)!HabilisTerminal"
$app = $null
foreach ($i in 1..60) {
    Start-Sleep 1
    $app = Get-Process habi -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($app) { break }
}
if (-not $app) { throw 'No habi window.' }

$script:held = @()
function Invoke-Api([string]$method, [hashtable]$parameters, [switch]$NoWait) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "habi-plugins-$($app.Id)", 'InOut', 'Asynchronous')
    $pipe.Connect(10000)
    $utf8 = [Text.UTF8Encoding]::new($false)
    $writer = [IO.StreamWriter]::new($pipe, $utf8); $writer.AutoFlush = $true; $writer.NewLine = "`n"
    $writer.WriteLine((@{ id = 1; method = $method; params = $parameters } | ConvertTo-Json -Compress -Depth 5))
    if ($NoWait) { $script:held += $pipe; return } # a command that opens a dialog answers when it closes
    $read = [IO.StreamReader]::new($pipe, $utf8).ReadLineAsync()
    if (-not $read.Wait(90000)) { throw "$method did not answer." }
    $pipe.Dispose()
    $answer = $read.Result | ConvertFrom-Json
    if (-not $answer.ok) { throw "$method`: $($answer.error.message)" }
    $answer.result
}
$script:step = 0
function Save-Screen([string]$label) {
    $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = [Drawing.Bitmap]::new($b.Width, $b.Height)
    [Drawing.Graphics]::FromImage($bitmap).CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size)
    $bitmap.Save(('{0}\{1:00}-{2}.png' -f $Out, ++$script:step, $label))
}
function Send-Keys([string]$keys) { & $ui keys -Process "pid:$($app.Id)" -Arg $keys }
function Send-Text([string]$text) { & $ui text -Process "pid:$($app.Id)" -Arg $text }

function Copy-ByPanel([string]$item, [string]$to) {
    Invoke-Api 'panels.navigate' @{ side = 'right'; target = $to } | Out-Null
    Invoke-Api 'panels.activate' @{ side = 'left' } | Out-Null
    Start-Sleep 2 # the panel follows its console and is listed again
    Invoke-Api 'panels.cursor' @{ side = 'left'; name = $item } | Out-Null
    Invoke-Api 'commands.run' @{ id = 'files.copy' } -NoWait
    Start-Sleep 2; Save-Screen copy
    Send-Keys enter
    Start-Sleep 2
}
function New-FolderByPanel([string]$in, [string]$folder) {
    Invoke-Api 'panels.navigate' @{ side = 'right'; target = $in } | Out-Null
    Invoke-Api 'panels.activate' @{ side = 'right' } | Out-Null
    Start-Sleep 2
    Invoke-Api 'commands.run' @{ id = 'files.mkdir' } -NoWait
    Start-Sleep 2
    Send-Text $folder
    Save-Screen mkdir
    Send-Keys enter
    Start-Sleep 2
}
function Invoke-Case([string]$label, [scriptblock]$body) {
    try { & $body }
    catch { "CASE FAILED: $label`: $_"; Save-Screen failed; try { Send-Keys 'esc' } catch { } }
}

# The console answers only when it is ready.
$ran = $null
foreach ($i in 1..12) {
    Start-Sleep 5
    try { $ran = Invoke-Api 'console.run' @{ command = "& '$inConsole'"; timeoutMs = 60000 }; break } catch { "console: $_" }
}
"console: $($ran | ConvertTo-Json -Compress)"
Clear-Screen
Start-Sleep 2

Invoke-Case 'copy into a folder' { Copy-ByPanel 'panel-copy.txt' "$target\deep\er" }
Invoke-Case 'copy a file' { Copy-ByPanel 'root-file.txt' $roaming }
Invoke-Case 'copy a tree' { Copy-ByPanel 'tree' $local }
Invoke-Case 'mkdir Roaming' { New-FolderByPanel $roaming 'HabiRootFolder' }
Invoke-Case 'copy into the new folder' { Copy-ByPanel 'panel-copy.txt' "$roaming\HabiRootFolder" }
Invoke-Case 'mkdir Local' { New-FolderByPanel $local 'HabiLocalFolder\inner' }
Invoke-Case 'mkdir Roaming\Microsoft' { New-FolderByPanel "$roaming\Microsoft" 'HabiMicrosoftFolder' }
Invoke-Case 'rename' {
    Invoke-Api 'panels.navigate' @{ side = 'right'; target = "$roaming\habi-rename.txt" } | Out-Null
    Invoke-Api 'panels.activate' @{ side = 'right' } | Out-Null
    Start-Sleep 2
    Invoke-Api 'panels.cursor' @{ side = 'right'; name = 'habi-rename.txt' } | Out-Null
    Invoke-Api 'commands.run' @{ id = 'files.rename' } -NoWait
    Start-Sleep 1
    Send-Keys 'ctrl+a'; Send-Text 'habi-renamed.txt'; Save-Screen rename
    Send-Keys enter
    Start-Sleep 2
}
Invoke-Case 'editor' {
    Invoke-Api 'files.edit' @{ path = "$roaming\habi-edit.txt" } | Out-Null
    Start-Sleep 2
    Send-Text 'edited '; Send-Keys f2
    Start-Sleep 2; Save-Screen editor
    Invoke-Api 'pages.close' @{} | Out-Null
}
Invoke-Case 'archive' {
    Invoke-Api 'panels.navigate' @{ side = 'right'; target = $roaming } | Out-Null
    Invoke-Api 'panels.activate' @{ side = 'left' } | Out-Null
    Start-Sleep 2
    Invoke-Api 'panels.cursor' @{ side = 'left'; name = 'pack.zip' } | Out-Null
    Send-Keys enter
    Start-Sleep 3
    Invoke-Api 'panels.cursor' @{ side = 'left'; name = 'from-archive.txt' } | Out-Null
    Invoke-Api 'commands.run' @{ id = 'files.copy' } -NoWait
    Start-Sleep 2; Save-Screen archive
    Send-Keys enter
    Start-Sleep 3
}
Save-Screen end

$script:bad = 0
function Get-Place([string]$relative) {
    $root, $rest = $relative -split '\\', 2
    $real = Test-Path (Join-Path ($root -eq 'Roaming' ? $roaming : $local) $rest)
    $stored = Test-Path "$private\$relative"
    $real -and $stored ? 'BOTH' : $real ? 'real' : $stored ? 'PRIVATE' : 'NOWHERE'
}
function Write-Result([string]$label, [bool]$good, [string]$text) {
    if (-not $good) { $script:bad++ }
    "$($good ? 'ok  ' : 'FAIL') $($label.PadRight(40)) $text"
}
$results = @(
    foreach ($case in @(
            , ('F5 into an existing folder', 'Roaming\HabiProbe\deep\er\panel-copy.txt')
            , ('F5, a file into Roaming', 'Roaming\root-file.txt')
            , ('F5, a folder into Local', 'Local\tree\sub\t.txt')
            , ('F7 in Roaming', 'Roaming\HabiRootFolder')
            , ('F5 into that folder', 'Roaming\HabiRootFolder\panel-copy.txt')
            , ('F7 in Local, two levels', 'Local\HabiLocalFolder\inner')
            , ('F7 in Roaming\Microsoft', 'Roaming\Microsoft\HabiMicrosoftFolder')
            , ('Rename in Roaming', 'Roaming\habi-renamed.txt')
            , ('Editor, a file in Roaming', 'Roaming\habi-edit.txt')
            , ('F5 from an archive into Roaming', 'Roaming\from-archive.txt')
            , ('Console: pwsh, a file', 'Roaming\habi-pwsh.txt')
            , ('Console: pwsh, a folder', 'Local\HabiPwshFolder')
            , ('Console: a program, a file', 'Roaming\habi-cmd.txt')
            , ('Console: a program, a folder', 'Local\HabiCmdFolder'))) {
        $place = Get-Place $case[1]
        Write-Result $case[0] ($place -eq 'real') $place
    }
    $edited = (Get-Content "$roaming\habi-edit.txt" -Raw).Trim()
    Write-Result 'Editor: the real file has the new text' ($edited -eq 'edited before') $edited
    Write-Result 'Rename: the old name is gone' (-not (Test-Path "$roaming\habi-rename.txt")) ''
    Write-Result 'Console: an existing file changed' ((Get-Content "$target\existing.txt") -eq 'after') ''
    Write-Result 'Console: an existing file deleted' (-not (Test-Path "$target\to-delete.txt")) ''
    $values = Get-ItemProperty HKCU:\Software\HabiProbe
    Write-Result 'Console: HKCU, pwsh' ($null -ne $values.pwsh -and (Test-Path HKCU:\Software\HabiProbePwsh)) ''
    Write-Result 'Console: HKCU, a program' ($null -ne $values.reg) ''
)
$results | Tee-Object "$Out\appdata.txt"
"Private store:"
Get-ChildItem $private -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($private.Length) } | Select-Object -First 40
"Access rights of a moved folder: "; (Get-Acl "$roaming\HabiRootFolder" -ErrorAction SilentlyContinue).Access | ForEach-Object { "  $($_.IdentityReference) $($_.FileSystemRights) inherited=$($_.IsInherited)" }
"Access rights of a usual folder: "; (Get-Acl $target).Access | ForEach-Object { "  $($_.IdentityReference) $($_.FileSystemRights) inherited=$($_.IsInherited)" }
"Windows $([Environment]::OSVersion.Version)"
Stop-Process -Id $app.Id -Force
$held | ForEach-Object { $_.Dispose() }
if ($bad) { throw "$bad results are not as they should be." }
