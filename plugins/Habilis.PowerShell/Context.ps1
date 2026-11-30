# Runs in the user's PowerShell console (issue #428), through Habilis Terminal's eval request, while the console waits
# for a command. $Request comes first: op (list, view, remove), category (variables, functions, aliases, modules,
# environment), start (the folder of what the session had when it started), name and path (the way into an object).
# Everything here only reads, except "remove". The answer is one line of JSON.

$ErrorActionPreference = 'Stop'
$start = $global:__Habi.Start
$limit = 2000

# What PowerShell makes by itself as commands run: never the user's own, though the session did not have them at the start.
$automatic = [System.Collections.Generic.HashSet[string]]::new([string[]] @(
        '$', '^', '?', '_', 'args', 'input', 'PSItem', 'Matches', 'LASTEXITCODE', 'StackTrace', 'foreach', 'switch',
        'this', 'PSBoundParameters', 'MyInvocation', 'PSCmdlet', 'PSScriptRoot', 'PSCommandPath', 'Error', 'Event',
        'EventArgs', 'EventSubscriber', 'Sender', 'ConsoleFileName'), [System.StringComparer]::OrdinalIgnoreCase)

function Get-HabiShort($Value) {
    if ($null -eq $Value) {
        return '$null'
    }

    if ($Value -is [string]) {
        $text = "'$Value'"
    }
    elseif ($Value -is [System.Collections.ICollection]) {
        return "Count = $($Value.Count)"
    }
    elseif ($Value -is [scriptblock]) {
        $text = "{ $Value }"
    }
    else {
        try {
            $text = [string] $Value
        }
        catch {
            $text = '?'
        }
    }

    Get-HabiLine $text
}

# One line of at most 300 characters: line breaks show as a return arrow.
function Get-HabiLine([string] $Text) {
    $Text = $Text -replace '\s*\r?\n\s*', " $([char] 0x21B5) "
    if ($Text.Length -gt 300) {
        $Text = $Text.Substring(0, 300) + [char] 0x2026
    }

    $Text
}

function Get-HabiTypeName($Value) {
    if ($null -eq $Value) {
        return ''
    }

    $type = $Value.GetType()
    if ($type.IsGenericType) {
        $arguments = ($type.GetGenericArguments() | ForEach-Object Name) -join ', '
        return "$($type.Name -replace '`\d+$', '')[$arguments]"
    }

    $type.Name
}

# A value the panel can go into: an object with properties, a list, a dictionary.
function Test-HabiFolder($Value) {
    -not ($null -eq $Value -or $Value -is [string] -or $Value -is [ValueType] -or $Value -is [scriptblock] -or $Value -is [type])
}

function New-HabiEntry([string] $Name, $Value, $Step) {
    [ordered]@{
        name   = $Name
        type   = Get-HabiTypeName $Value
        value  = Get-HabiShort $Value
        folder = Test-HabiFolder $Value
        step   = $Step
    }
}

# The value at the request's path: a variable, then properties, list items and dictionary keys.
function Resolve-HabiValue {
    $value = Get-Variable -Scope Global -Name $Request.name -ValueOnly
    foreach ($step in @($Request.path)) {
        if ($null -eq $step) {
            continue
        }

        switch ($step.k) {
            'p' {
                $value = $value.PSObject.Properties[[string] $step.v].Value
            }
            'k' {
                $key = @($value.Keys)[[int] $step.v]
                $value = $value[$key]
            }
            'i' {
                $index = [int] $step.v
                if ($value -is [System.Collections.IList]) {
                    $value = $value[$index]
                }
                else {
                    $i = 0
                    $found = $null
                    foreach ($item in $value) {
                        if ($i -eq $index) {
                            $found = $item
                            break
                        }

                        $i++
                    }

                    $value = $found
                }
            }
        }
    }

    , $value
}

function Get-HabiChildren($Value) {
    $entries = [System.Collections.Generic.List[object]]::new()
    if ($Value -is [System.Collections.IDictionary]) {
        $i = 0
        foreach ($key in $Value.Keys) {
            if ($i -ge $limit) {
                break
            }

            $entries.Add((New-HabiEntry "[$(Get-HabiShort $key)]" $Value[$key] @{ k = 'k'; v = $i }))
            $i++
        }
    }
    elseif ($Value -is [System.Collections.IEnumerable] -and $Value -isnot [string]) {
        $i = 0
        foreach ($item in $Value) {
            if ($i -ge $limit) {
                break
            }

            $entries.Add((New-HabiEntry "[$i]" $item @{ k = 'i'; v = $i }))
            $i++
        }
    }
    else {
        foreach ($property in $Value.PSObject.Properties) {
            try {
                $item = $property.Value
            }
            catch {
                $item = "<$($_.Exception.InnerException.Message ?? $_.Exception.Message)>"
            }

            $entries.Add((New-HabiEntry $property.Name $item @{ k = 'p'; v = $property.Name }))
        }
    }

    , $entries
}

function Test-HabiStart([string] $Set, [string] $Name) {
    $null -ne $start -and $start.$Set.Contains($Name)
}

function Get-HabiList {
    $entries = [System.Collections.Generic.List[object]]::new()
    $startCount = 0
    switch ($Request.category) {
        'variables' {
            if ($Request.name) {
                return [ordered]@{ entries = (Get-HabiChildren (Resolve-HabiValue)); start = 0; tracked = $null -ne $start }
            }

            foreach ($variable in Get-Variable -Scope Global) {
                if ($variable.Name.StartsWith('__Habi')) {
                    continue
                }

                $atStart = $automatic.Contains($variable.Name) -or (Test-HabiStart Variables $variable.Name)
                if ($atStart) {
                    $startCount++
                }

                if ($atStart -eq [bool] $Request.start) {
                    $entries.Add((New-HabiEntry $variable.Name $variable.Value $null))
                }
            }
        }
        'functions' {
            foreach ($function in Get-ChildItem function:) {
                if ($function.Name.StartsWith('__Habi') -or $function.Name -cmatch '^[A-Z][a-z]+-Habi[A-Z]') {
                    continue
                }

                $atStart = Test-HabiStart Functions $function.Name
                if ($atStart) {
                    $startCount++
                }

                if ($atStart -eq [bool] $Request.start) {
                    $entries.Add([ordered]@{
                            name   = $function.Name
                            type   = [string] $function.CommandType
                            value  = Get-HabiLine ([string] $function.Definition).Trim()
                            source = $function.Source
                        })
                }
            }
        }
        'aliases' {
            foreach ($alias in Get-ChildItem alias:) {
                $atStart = Test-HabiStart Aliases $alias.Name
                if ($atStart) {
                    $startCount++
                }

                if ($atStart -eq [bool] $Request.start) {
                    $entries.Add([ordered]@{ name = $alias.Name; type = 'Alias'; value = $alias.Definition; source = $alias.Source })
                }
            }
        }
        'modules' {
            foreach ($module in Get-Module) {
                $entries.Add([ordered]@{ name = $module.Name; type = [string] $module.ModuleType; value = [string] $module.Version; source = $module.Path })
            }
        }
        'environment' {
            foreach ($variable in Get-ChildItem env:) {
                $changed = $null -ne $start -and $start.Environment[$variable.Name] -cne $variable.Value
                $entries.Add([ordered]@{ name = $variable.Name; type = ''; value = Get-HabiLine $variable.Value; changed = $changed })
            }
        }
    }

    [ordered]@{ entries = @($entries); start = $startCount; tracked = $null -ne $start }
}

function Get-HabiView {
    $name = [string] $Request.name
    switch ($Request.category) {
        'variables' {
            $value = Resolve-HabiValue
            if ($null -eq $value) {
                return '$null'
            }

            if ($value -is [string] -or $value -is [ValueType]) {
                return [string] $value
            }

            if ($value -is [scriptblock]) {
                return "{$value}"
            }

            $header = "$(Get-HabiTypeName $value)`n`n"
            if ($value -is [System.Collections.IDictionary]) {
                return $header + (($value.GetEnumerator() | Select-Object -First $limit | Format-Table -AutoSize -Wrap | Out-String -Width 200).Trim())
            }

            return $header + ((@($value) | Select-Object -First $limit | Format-List * -Force | Out-String -Width 200).Trim())
        }
        'functions' {
            $function = Get-Item -LiteralPath "function:$name"
            return "function $name {$($function.Definition)}"
        }
        'aliases' {
            return (Get-Item -LiteralPath "alias:$name" | Format-List * | Out-String -Width 200).Trim()
        }
        'modules' {
            $module = Get-Module -Name $name | Select-Object -First 1
            $commands = ($module.ExportedCommands.Keys | Sort-Object) -join "`n"
            return ($module | Format-List Name, Version, ModuleType, Path, Description, Author, CompanyName, PowerShellVersion | Out-String -Width 200).Trim() + "`n`nCommands:`n$commands"
        }
        'environment' {
            $value = [System.Environment]::GetEnvironmentVariable($name)
            if ($name -match 'PATH' -and $value -match [regex]::Escape([System.IO.Path]::PathSeparator)) {
                return $value -split [regex]::Escape([System.IO.Path]::PathSeparator) -join "`n"
            }

            return $value
        }
    }
}

function Remove-HabiItem {
    foreach ($name in @($Request.names)) {
        switch ($Request.category) {
            'variables' { Remove-Variable -Scope Global -Name $name -Force }
            'functions' { Remove-Item -LiteralPath "function:$name" -Force }
            'aliases' { Remove-Item -LiteralPath "alias:$name" -Force }
            'modules' { Remove-Module -Name $name -Force }
            'environment' { Remove-Item -LiteralPath "env:$name" }
        }
    }

    [ordered]@{ removed = @($Request.names).Count }
}

$answer = switch ($Request.op) {
    'list' { Get-HabiList }
    'view' { [ordered]@{ text = [string] (Get-HabiView) } }
    'remove' { Remove-HabiItem }
}

ConvertTo-Json -InputObject $answer -Depth 5 -Compress -WarningAction Ignore
