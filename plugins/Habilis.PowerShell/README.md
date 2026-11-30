# PowerShell Context plugin

The PowerShell console of the tab in front as a panel (issue #428): write a script in the console and watch what it
leaves behind in a panel.

Open **PowerShell context** from F11 or a drive menu, or type `psctx:` on the command line.

- **Variables:** name, type and value. Variables the session had when it started (built-in and from the profile) are
  in the `(at start)` folder, so your own stand out.
- **Enter** goes inside a value, as in a debugger: an object shows its properties, a list its items, a hashtable its
  keys. `..` or Ctrl+PgUp goes back.
- **Functions, Aliases:** what the session defined, with the profile's and the built-in ones under `(at start)`.
- **Modules:** the loaded modules, their version, kind and path.
- **Environment:** `env:`; variables set or changed in this session are coloured.
- **F3** shows a whole value (`Format-List`), a function's text, an alias, a module with its commands, or a PATH-like
  variable one entry per line.
- **F8** removes a variable, function, alias or environment variable from the session, or unloads a module.

The panel updates by itself after every command and when another console tab comes to the front. While a command runs,
PowerShell is busy and cannot answer: the panel keeps what it showed. It works with the PowerShell console only (not
zsh or bash) and needs Habilis Terminal with SDK 1.11.

The plugin runs `Context.ps1` in the console's session to read it. That script only reads, except for F8; it leaves the
typed line, the history and `$Error` as they were.

## Test plan

1. In the console: `$order = [pscustomobject]@{ Id = 7; Lines = 'tea', 'bread'; Meta = @{ a = 1 } }`. Open `psctx:` in
   the other panel: `order` is in Variables, `(at start)` holds `PSHOME` and the like.
2. Enter on `order`, then on `Lines`: `[0] 'tea'`, `[1] 'bread'`. Back with `..`.
3. Run `$order.Id = 8` in the console: the panel shows 8 without Ctrl+R.
4. F3 on `order`: the whole object. F8 on `order`: it is gone, and `$order` is empty in the console.
5. `function Hi { 'hi' }`, `Set-Alias hh Hi`, `$env:X = 1`: they appear under Functions, Aliases and (coloured) Environment.
6. Open a second console tab (Ctrl+Shift+T): the panel shows that console's variables; switch back.
7. Run `Start-Sleep 10` and press Ctrl+R in the panel: it says the console is busy and keeps its rows.
