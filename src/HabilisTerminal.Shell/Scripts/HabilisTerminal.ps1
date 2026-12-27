# Habilis Terminal shell integration for PowerShell 7+ (SPEC §7).
#
# Dot-sourced after the user's profile. It wraps the prompt that the profile (or oh-my-posh) defined and adds
# invisible OSC sequences around it; the visible prompt is unchanged. Requests from Habilis Terminal arrive
# as the F24 key, with the request itself in "$env:HABI_CHANNEL\request.json".
#
#   OSC 133;A / 133;B        prompt starts / prompt ends, waiting for input
#   OSC 133;C / 133;D;code   command accepted / command finished
#   OSC 9;9;"path"           current file system directory
#   OSC 7731;habi;...        Habilis Terminal messages (ack, restore-pending, focus-panel, panel-key, command-start, command-line)

if ($global:__Habi -or -not $env:HABI_CHANNEL) {
    return
}

$global:__Habi = [pscustomobject]@{
    Channel          = $env:HABI_CHANNEL
    OriginalPrompt   = $function:prompt
    OriginalReadLine = $function:PSConsoleHostReadLine
    CommandRan       = $false
    Restore          = $null
    EscapeFunction   = (Get-PSReadLineKeyHandler -Chord Escape | Select-Object -First 1).Function
    EnterFunction    = (Get-PSReadLineKeyHandler -Chord Enter | Select-Object -First 1).Function
}

function global:__HabiOsc([string] $Payload) {
    "$([char]0x1b)]$Payload$([char]7)"
}

# PSReadLine draws in UTF-8, but gives a script key handler the console's original code page. A handler that changes the
# line would draw every character outside that code page as '?' (Cyrillic under 437), so it switches first. PSReadLine
# sets its own encoding again after the handler, and the original one when the line is done.
function global:__HabiDrawUnicode {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}

# Command blocks (#266), a setting: the folder and the git branch on a dim line of their own, then a short "PS> ". The
# console draws a thin line above each prompt. The user's own prompt is not called in this mode.
function global:__HabiBlockPrompt($location) {
    $esc = [char]0x1b
    $path = $location.Path
    $branch = $null
    if ($location.Provider.Name -eq 'FileSystem') {
        $path = $location.ProviderPath
        $homePath = [Environment]::GetFolderPath('UserProfile').TrimEnd('\')
        if ($homePath -and ($path -eq $homePath -or $path.StartsWith("$homePath\", [StringComparison]::OrdinalIgnoreCase))) {
            $path = '~' + $path.Substring($homePath.Length)
        }

        $branch = __HabiGitBranch $location.ProviderPath
    }

    $line = "$esc[90m"
    if ($env:CONDA_DEFAULT_ENV) {
        $line += "($env:CONDA_DEFAULT_ENV) "
    }

    $line += $path
    if ($branch) {
        $line += "  $esc[36m$branch"
    }

    __HabiExtraPromptLines 1
    "$line$esc[0m`nPS> "
}

# PSReadLine redraws the prompt's last line only unless told how many lines come before it.
function global:__HabiExtraPromptLines([int] $Count) {
    if ((Get-Command Set-PSReadLineOption -ErrorAction Ignore) -and (Get-PSReadLineOption).ExtraPromptLineCount -ne $Count) {
        Set-PSReadLineOption -ExtraPromptLineCount $Count
    }
}

# The branch from .git\HEAD, without running git: a prompt must stay fast.
function global:__HabiGitBranch([string] $Folder) {
    try {
        $dir = [System.IO.DirectoryInfo]::new($Folder)
        while ($dir) {
            $git = Join-Path $dir.FullName '.git'
            $head = $null
            if ([System.IO.Directory]::Exists($git)) {
                $head = Join-Path $git 'HEAD'
            }
            elseif ([System.IO.File]::Exists($git)) {
                $target = ([System.IO.File]::ReadAllText($git) -replace '^gitdir:\s*', '').Trim()
                if (-not [System.IO.Path]::IsPathRooted($target)) {
                    $target = Join-Path $dir.FullName $target
                }

                $head = Join-Path $target 'HEAD'
            }

            if ($head) {
                if (-not [System.IO.File]::Exists($head)) {
                    return $null
                }

                $text = [System.IO.File]::ReadAllText($head).Trim()
                if ($text -match '^ref:\s*refs/heads/(.+)$') {
                    return $Matches[1]
                }

                return $text.Substring(0, [Math]::Min(7, $text.Length))
            }

            $dir = $dir.Parent
        }
    }
    catch {
    }

    $null
}

function global:prompt {
    # Must be the first statement: the status of the user's last command.
    $commandSucceeded = $global:?
    $state = $global:__Habi
    $result = [System.Text.StringBuilder]::new()

    if ($state.CommandRan) {
        $exitCode = if ($commandSucceeded) { 0 } elseif ($global:LASTEXITCODE) { $global:LASTEXITCODE } else { 1 }
        [void] $result.Append((__HabiOsc "133;D;$exitCode"))
        $state.CommandRan = $false
    }

    [void] $result.Append((__HabiOsc '133;A'))

    $location = $ExecutionContext.SessionState.Path.CurrentLocation
    if ($location.Provider.Name -eq 'FileSystem') {
        [void] $result.Append((__HabiOsc "9;9;`"$($location.ProviderPath)`""))
    }

    if ($null -ne $state.Restore) {
        [void] $result.Append((__HabiOsc '7731;habi;restore-pending'))
    }

    # Let the original prompt see the same $? as without us (the trick VS Code uses).
    if (-not $commandSucceeded) {
        Write-Error 'failure' -ErrorAction Ignore
    }

    if (Test-Path -LiteralPath (Join-Path $state.Channel 'command-blocks')) {
        [void] $result.Append((__HabiBlockPrompt $location))
    }
    else {
        __HabiExtraPromptLines 0
        [void] $result.Append((& $state.OriginalPrompt) -join '')
    }

    [void] $result.Append((__HabiOsc '133;B'))
    $result.ToString()
}

if ($global:__Habi.OriginalReadLine) {
    function global:PSConsoleHostReadLine {
        $line = & $global:__Habi.OriginalReadLine
        $global:__Habi.CommandRan = $true
        # The line, for the console's tab (issue #119).
        [Console]::Write((__HabiOsc "7731;habi;command-line;$([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$line)))"))
        # Where the output starts and the console size, for the console that grows over the panels (issue #82).
        try {
            [Console]::Write((__HabiOsc "7731;habi;command-start;$([Console]::CursorTop);$([Console]::WindowHeight);$([Console]::WindowWidth)"))
        } catch {
            # No console size (redirected): the host simply does not grow the console.
        }
        [Console]::Write((__HabiOsc '133;C'))
        $line
    }
}

# Draws the prompt again, for the new folder. PSReadLine draws it at the row it remembers; when the console got lower
# since (issue #263), that row is gone and it throws. The prompt then goes on the cursor's row, which is the prompt's
# own row now: it is cleared first, and PSReadLine draws the prompt and the typed text there and remembers the row.
function global:__HabiInvokePrompt {
    try {
        [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt()
    }
    catch {
        $row = [Math]::Max(0, [Math]::Min([Console]::CursorTop, [Console]::BufferHeight - 1))
        [Console]::SetCursorPosition(0, $row)
        [Console]::Write(' ' * [Math]::Max(0, [Console]::BufferWidth - 1))
        [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt($null, $row)
    }
}

Set-PSReadLineKeyHandler -Chord F24 -BriefDescription HabilisTerminalRequest -Description 'Habilis Terminal request' -ScriptBlock {
    __HabiDrawUnicode
    $state = $global:__Habi
    $file = Join-Path $state.Channel 'request.json'
    if (-not (Test-Path -LiteralPath $file)) {
        return
    }

    $request = Get-Content -LiteralPath $file -Raw -Encoding utf8 | ConvertFrom-Json
    Remove-Item -LiteralPath $file -Force -ErrorAction Ignore
    $status = 'ok'

    try {
        switch ($request.op) {
            'cd' {
                Set-Location -LiteralPath $request.path -ErrorAction Stop
                __HabiInvokePrompt
            }
            'run' {
                $line = $null
                $cursor = $null
                [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref] $line, [ref] $cursor)
                if ($line.Length -gt 0) {
                    $state.Restore = @{ Line = $line; Cursor = $cursor }
                }
                [Microsoft.PowerShell.PSConsoleReadLine]::Replace(0, $line.Length, $request.command)
                [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine()
            }
            'restore' {
                if ($null -ne $state.Restore) {
                    [Microsoft.PowerShell.PSConsoleReadLine]::Insert($state.Restore.Line)
                    [Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition($state.Restore.Cursor)
                    $state.Restore = $null
                }
            }
            'insert' {
                [Microsoft.PowerShell.PSConsoleReadLine]::Insert($request.text)
            }
            'eval' {
                # A plugin reads the session's state (issue #428): the output goes to a file, nothing to the screen,
                # and errors the script leaves in $Error are taken out again.
                $errors = $global:Error.Count
                try {
                    $items = @(& ([scriptblock]::Create($request.script)))
                    $text = if ($items.Count -eq 1 -and $items[0] -is [string]) { $items[0] } else { $items | Out-String -Width 4096 }
                    [System.IO.File]::WriteAllText($request.result, [string] $text, [System.Text.UTF8Encoding]::new($false))
                }
                catch {
                    $status = "error;$(($_.Exception.Message -replace '[ -;]', ' ').Trim())"
                }

                while ($global:Error.Count -gt $errors) {
                    $global:Error.RemoveAt(0)
                }
            }
            default {
                $status = "error;unknown request '$($request.op)'"
            }
        }
    }
    catch {
        # Keep the message on one line and free of OSC terminators.
        $message = ($_.Exception.Message -replace '[\x00-\x1f;]', ' ').Trim()
        $status = "error;$message"
    }

    [Console]::Write((__HabiOsc "7731;habi;ack;$($request.id);$status"))
}

# Plugin addresses (issue #49): Enter on a line starting with a plugin prefix and a colon ("s3:...", "sqs:...")
# opens the plugin panel instead of running the line, as Far's command-line prefixes do. Habilis Terminal keeps the
# prefixes, one per line, in the 'prefixes' file of the channel. A plugin can also catch a command in front of its
# address ("cd s3://bucket/", issue #140): the 'commands' file holds "cd s3", one per line. Other lines run as before.
function global:__HabiSendLine($line, $message, $text) {
    [Microsoft.PowerShell.PSConsoleReadLine]::AddToHistory($line)
    [Microsoft.PowerShell.PSConsoleReadLine]::RevertLine()
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))
    [Console]::Write((__HabiOsc "7731;habi;$message;$encoded"))
}

function global:__HabiOpenAddress($line, $address) {
    __HabiSendLine $line 'open-address' $address
}

function global:__HabiEnter($key, $arg) {
    __HabiDrawUnicode
    $state = $global:__Habi
    $line = $null
    $cursor = $null
    [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref] $line, [ref] $cursor)

    # "goto <path or address>" (issue #152): the panel goes there, as a paste into the drive menu does.
    if ($line -match '^\s*goto\s+(\S.*?)\s*$') {
        __HabiSendLine $line 'goto' $Matches[1]
        return
    }

    # "cd" as in Far (issue #245): %VARIABLES% are expanded, as cmd and Far do, and a file's path goes to its folder
    # with the file under the cursor. Only a place that exists is taken; any other cd runs as before.
    if ($line -match '^\s*(?:cd|chdir|sl|Set-Location)\s+(["'']?)([^"'']+?)\1\s*$') {
        $target = $Matches[2]
        # "\\server" alone is no folder: a plugin lists its shares (#496). Asking the disk about it could take long.
        if ($target -match '^(?:\\\\|//)[^\\/?.][^\\/]*[\\/]*$') {
            __HabiSendLine $line 'plugin-cd' $target
            return
        }

        $expanded = [Environment]::ExpandEnvironmentVariables($target)
        $isFile = $false
        $exists = $false
        try {
            $isFile = Test-Path -LiteralPath $expanded -PathType Leaf
            $exists = $isFile -or (Test-Path -LiteralPath $expanded -PathType Container)
        }
        catch {
        }

        if ($exists -and ($isFile -or $expanded -ne $target)) {
            __HabiSendLine $line 'cd-path' (Resolve-Path -LiteralPath $expanded).ProviderPath
            return
        }

        # No such local place: with a plugin panel active the name is the plugin's, relative to where it is, as in Far
        # (#381); a URL may be a plugin's too, such as a queue's (#382). The host says so when nothing takes it.
        # A plugin's own prefix ("cd s3://...") is caught below, as an address command.
        $url = $false
        if ($target -match '^([A-Za-z][A-Za-z0-9+.-]*)://') {
            $scheme = $Matches[1]
            $known = foreach ($name in 'prefixes', 'commands') {
                $file = Join-Path $state.Channel $name
                if (Test-Path -LiteralPath $file) {
                    @(Get-Content -LiteralPath $file -Encoding utf8) | Where-Object { $_ -eq $scheme -or $_ -match "^\S+ $([regex]::Escape($scheme))$" }
                }
            }
            $url = -not $known
        }

        if (-not $exists -and ($url -or (Test-Path -LiteralPath (Join-Path $state.Channel 'plugin-panel')))) {
            __HabiSendLine $line 'plugin-cd' $target
            return
        }
    }

    $prefixes = Join-Path $state.Channel 'prefixes'
    # "sqs:" alone counts too (the plugin's default location).
    if ($line -match '^\s*([A-Za-z][A-Za-z0-9]*):(\S|\s*$)' -and (Test-Path -LiteralPath $prefixes)) {
        $prefix = $Matches[1]
        if (@(Get-Content -LiteralPath $prefixes -Encoding utf8) -contains $prefix) {
            __HabiOpenAddress $line $line.Trim()
            return
        }
    }

    $commands = Join-Path $state.Channel 'commands'
    if ($line -match '^\s*(\S+)\s+(["'']?)(([A-Za-z][A-Za-z0-9]*):.*?)\2\s*$' -and (Test-Path -LiteralPath $commands)) {
        $address = $Matches[3]
        if (@(Get-Content -LiteralPath $commands -Encoding utf8) -contains "$($Matches[1]) $($Matches[4])") {
            __HabiOpenAddress $line $address
            return
        }
    }

    # Whatever Enter did before (AcceptLine by default, ValidateAndAcceptLine in some profiles).
    $function = $state.EnterFunction
    if (-not $function -or -not [Microsoft.PowerShell.PSConsoleReadLine].GetMethod($function)) {
        $function = 'AcceptLine'
    }

    [Microsoft.PowerShell.PSConsoleReadLine]::$function($key, $arg)
}

Set-PSReadLineKeyHandler -Chord Enter -BriefDescription HabilisTerminalEnter -Description 'Run the line, open a plugin address, or open the panel item on an empty line' -ScriptBlock {
    param($key, $arg)
    if (-not (__HabiPanelKey 'Enter')) {
        __HabiEnter $key $arg
    }
}

# Keys whose meaning depends on the command line, as in Far (issues #85, #90). While a panel has the keys, Habilis
# Terminal keeps the 'panel-mode' file in the channel; on an empty line these keys then go back to the panel
# (OSC 7731;habi;panel-key;<name>). With text on the line, or inside the console (reached by a click), they do
# whatever they were bound to before.
function global:__HabiPanelKey([string] $Name) {
    $line = $null
    $cursor = $null
    [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref] $line, [ref] $cursor)
    if ($line.Length -eq 0 -and (Test-Path -LiteralPath (Join-Path $global:__Habi.Channel 'panel-mode'))) {
        [Console]::Write((__HabiOsc "7731;habi;panel-key;$Name"))
        return $true
    }

    $false
}

# The second group are PowerShell's keys and the panel's too (issue #431): F8 searches the history for the typed
# beginning, Ctrl+Left goes back a word; on an empty line they are the panel's (F8 deletes). Keyed by modifiers and key.
$global:__Habi | Add-Member -NotePropertyName PanelKeys -NotePropertyValue @{}
foreach ($entry in @(
        @('LeftArrow', 'Left', 'BackwardChar'),
        @('RightArrow', 'Right', 'ForwardChar'),
        @('Home', 'Home', 'BeginningOfLine'),
        @('End', 'End', 'EndOfLine'),
        @('Delete', 'Delete', 'DeleteChar'),
        @('Backspace', 'Backspace', 'BackwardDeleteChar'),
        @('Tab', 'Tab', 'TabCompleteNext'),
        @('F1', 'F1', 'ShowCommandHelp'),
        @('F2', 'F2', 'SwitchPredictionView'),
        @('F3', 'F3', 'CharacterSearch'),
        @('Shift+F3', 'Shift+F3', 'CharacterSearchBackward'),
        @('F4', 'F4', 'ShowFullPredictionTooltip'),
        @('F8', 'F8', 'HistorySearchBackward'),
        @('Shift+F8', 'Shift+F8', 'HistorySearchForward'),
        @('Ctrl+a', 'Ctrl+A', 'SelectAll'),
        @('Ctrl+c', 'Ctrl+C', 'CopyOrCancelLine'),
        @('Ctrl+l', 'Ctrl+L', 'ClearScreen'),
        @('Ctrl+LeftArrow', 'Ctrl+Left', 'BackwardWord'),
        @('Ctrl+RightArrow', 'Ctrl+Right', 'NextWord'),
        @('Ctrl+PageUp', 'Ctrl+PgUp', 'ScrollDisplayUpLine'),
        @('Ctrl+PageDown', 'Ctrl+PgDn', 'ScrollDisplayDownLine'))) {
    $chord, $name, $default = $entry
    $function = (Get-PSReadLineKeyHandler -Chord $chord | Select-Object -First 1).Function
    if (-not $function -or -not [Microsoft.PowerShell.PSConsoleReadLine].GetMethod($function)) {
        $function = $default
    }

    $modifiers = [System.ConsoleModifiers]::None
    if ($chord -match '(^|\+)Ctrl\+') { $modifiers = $modifiers -bor [System.ConsoleModifiers]::Control }
    if ($chord -match '(^|\+)Shift\+') { $modifiers = $modifiers -bor [System.ConsoleModifiers]::Shift }
    $consoleKey = ($chord -split '\+')[-1] -replace '^([a-z])$', { $_.Value.ToUpperInvariant() }
    $global:__Habi.PanelKeys["$([int] $modifiers)|$consoleKey"] = @($name, $function)
    Set-PSReadLineKeyHandler -Chord $chord -BriefDescription "HabilisTerminal$name" -Description "$name, or the panel's $name on an empty line" -ScriptBlock {
        param($key, $arg)
        $modifiers = [int] ($key.Modifiers -band ([System.ConsoleModifiers]::Control -bor [System.ConsoleModifiers]::Shift))
        $name, $function = $global:__Habi.PanelKeys["$modifiers|$($key.Key)"]
        if (-not $function) {
            return
        }

        if (-not (__HabiPanelKey $name)) {
            __HabiDrawUnicode
            [Microsoft.PowerShell.PSConsoleReadLine]::$function($key, $arg)
        }
    }
}

# Gray +, - and *: select files on an empty line, typed on a line with text, as in Far. PSReadLine cannot tell them
# from the main keyboard's, so Habilis Terminal sends them as F13..F15 while a panel has the keys.
$global:__Habi | Add-Member -NotePropertyName GrayKeys -NotePropertyValue @{
    F13 = @('Add', '+')
    F14 = @('Subtract', '-')
    F15 = @('Multiply', '*')
}
foreach ($chord in $global:__Habi.GrayKeys.Keys) {
    Set-PSReadLineKeyHandler -Chord $chord -BriefDescription "HabilisTerminalGray$chord" -Description 'Habilis Terminal gray key' -ScriptBlock {
        param($key, $arg)
        $name, $text = $global:__Habi.GrayKeys[$key.Key.ToString()]
        if (-not (__HabiPanelKey $name)) {
            __HabiDrawUnicode
            [Microsoft.PowerShell.PSConsoleReadLine]::Insert($text)
        }
    }
}

# Esc: on an empty line the panel's Esc while a panel has the keys; inside the console it goes back to the panels
# while they are shown ('panels-shown' file in the channel). Otherwise whatever it was bound to before (RevertLine).
Set-PSReadLineKeyHandler -Chord Escape -BriefDescription HabilisTerminalEscape -Description 'Clear the line, or go back to the panel on an empty line' -ScriptBlock {
    param($key, $arg)
    $state = $global:__Habi
    if (__HabiPanelKey 'Escape') {
        return
    }

    $line = $null
    $cursor = $null
    [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref] $line, [ref] $cursor)
    if ($line.Length -eq 0 -and (Test-Path -LiteralPath (Join-Path $state.Channel 'panels-shown'))) {
        [Console]::Write((__HabiOsc '7731;habi;focus-panel'))
        return
    }

    __HabiDrawUnicode
    $function = $state.EscapeFunction
    if (-not $function -or -not [Microsoft.PowerShell.PSConsoleReadLine].GetMethod($function)) {
        $function = 'RevertLine'
    }

    [Microsoft.PowerShell.PSConsoleReadLine]::$function($key, $arg)
}

# What the session had when it started, after the profile (issue #428): the PowerShell Context plugin shows these apart,
# so the user's own variables, functions and aliases stand out. Names only; environment values, to mark changed ones.
$global:__Habi | Add-Member -NotePropertyName Start -NotePropertyValue ([pscustomobject]@{
        Variables   = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-Variable -Scope Global).Name, [System.StringComparer]::OrdinalIgnoreCase)
        Functions   = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-ChildItem function:).Name, [System.StringComparer]::OrdinalIgnoreCase)
        Aliases     = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-ChildItem alias:).Name, [System.StringComparer]::OrdinalIgnoreCase)
        Environment = [System.Environment]::GetEnvironmentVariables()
    })
