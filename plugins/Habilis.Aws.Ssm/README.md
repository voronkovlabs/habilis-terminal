# Parameter Store plugin

A Habilis Terminal panel with the AWS Systems Manager Parameter Store of one AWS account and region. Parameter names
are split by `/` into folders, and values are shown decrypted. From the panel you can do what the AWS console's
Parameter Store pages do:
- create, edit, delete and search parameters;
- see the version history, and move labels;
- edit tags;
- change the account's Parameter Store settings.

Implements issue #448.

## Install

Build with `tools/plugins/Build-Plugins.ps1`, then copy `artifacts/plugins/aws.ssm` into
`%LOCALAPPDATA%\VoronkovLabs\HabilisTerminal\plugins\aws.ssm` (or the `plugins` folder next to a portable `habi.exe`) and
restart Habilis Terminal. No administrator rights are needed.

## Open

- F11 > **Parameter Store**, or the drive menu (Alt+F1 / Alt+F2) > Plugins > **Parameter Store**.
- The command line:
  - `ssm:` opens with the profile and region from the settings;
  - `ssm:prod` opens profile `prod` in its configured region;
  - `ssm:prod/eu-west-1` opens that region;
  - `ssm:prod/eu-west-1/app/prod` opens a folder;
  - `ssm:prod/eu-west-1/app/prod/db-url` opens the folder with the cursor on that parameter;
  - `ssm:prod/eu-west-1/app?name=db&type=SecureString` opens a search.
- `cd arn:aws:ssm:eu-west-1:123456789012:parameter/app/prod/db-url` opens the parameter's folder in that region, with
  the cursor on the parameter.
- `..` at the root returns to the folder the panel showed before.

## Go to a parameter

With the panel open, in the profile and region it shows:
- `cd /app/prod/db-url` in the console goes to the parameter's folder with the cursor on it; a folder's path opens the
  folder. A relative path works from the current folder: `cd db-url`, `cd ../dev/db-url`, `cd ..`. A parameter's ARN
  goes to the ARN's region.
- **Ctrl+G** asks for the path. The field starts with the current folder, so a name can be typed after it; a full path,
  a relative one, an ARN or an `ssm:` address can replace it.
- A path that names neither a parameter nor a folder opens the nearest folder above it that has something in it, with
  the cursor on the name closest to the one typed (`ulr` finds `url`), and the status line says "Not found: <path>".
  A folder made with F7 counts as existing while it is shown.

## Keys

In a folder:

| Key | Action |
|---|---|
| Enter | On a folder: go inside it. On a parameter: its versions |
| Shift+F4 | Create a parameter. The name starts with the current folder |
| F4 | Edit the parameter under the cursor. Saving makes a new version; the name cannot change |
| F8 | Delete the selected parameters. Deleting a folder deletes every parameter under it, after a second confirmation that lists them |
| F7 | Make a folder. It stays in the panel until a parameter is created in it |
| F3 | The parameter: type, tier, data type, version, modified, by whom, description, KMS key, allowed pattern, policies, tags, and the value (indented when it is JSON) |
| Ctrl+Q | The value in the other panel |
| F5 | Save values as files in the other panel's folder: one file per parameter, named after it, holding the value as stored (SecureString decrypted). A folder becomes a folder |
| F5 from a folder | Each file becomes a parameter in this folder, named after it, of a type chosen once (String, StringList or SecureString), Standard tier. A local folder becomes a parameter folder. Existing names are asked about |
| Ctrl+G | Go to a parameter or folder by its path (see above) |
| Alt+F7 | Find parameters under this folder: name contains, type, tier, label, data type, KMS key. `..` leaves the search |
| Shift+F2 | Switch profile and region |
| Ctrl+R | Refresh |
| Ctrl+1 / Ctrl+2 / Ctrl+3 | Layouts: values / details (type, tier, version, modified, by whom, description) / names only |
| Ctrl+L | Summary in the other panel: profile, region, folder, counts, load time, credentials |
| F9 > Commands > Plugin panel commands | All commands, including Version history, Edit tags, Parameter Store account settings and Settings |

SecureString parameters are coloured; a parameter whose expiration policy has run out is marked as bad.

Inside a parameter's versions (`..` returns to the folder, with the cursor on the parameter):

| Key | Action |
|---|---|
| F3 / Enter | The version: labels, type, tier, modified, by whom, description, policies, value |
| F4 | Edit the version's labels. Adding a label that another version has moves it here |
| F5 | Save the version's value as `<name>.v<version>` |
| F9 > Restore this version | Write this version's value as a new version |
| F9 > Edit tags | The parameter's tags |
| Ctrl+G | Go to a parameter or folder; a relative path starts from the parameter's folder |

## The edit form

- **Name** (create only): the full name, e.g. `/app/prod/db-url`. Letters, digits and `. - _ /`; at most 15 levels and
  2048 characters; it cannot start with `aws` or `ssm`.
- **Description**, **Value** (several lines).
- **Type**: String, StringList (comma-separated values) or SecureString.
- **KMS key** (SecureString): `alias/aws/ssm` is the account's default key. You can also type a key ID, a key ARN or
  `alias/name`. Editing keeps the parameter's key.
- **Tier**: Standard (up to 4 KB, free), Advanced (up to 8 KB, policies, charged) or Intelligent-Tiering. An Advanced
  parameter cannot go back to Standard, so its form offers only Advanced.
- **Data type**: text, `aws:ec2:image` (AWS checks that the value is an AMI ID) or `aws:ssm:integration`.
- **Allowed pattern**: a regular expression every value must match.
- **Policies** (Advanced tier):
  - **Expires at** (UTC, e.g. `2026-12-31 18:00`);
  - **Notify before expiration** (e.g. `15 days` or `6 hours`);
  - **Notify if unchanged for**.
  
  Clearing them all removes the policies.
- **Tags** (create only; later through Edit tags): one per line, `key=value`.

The form checks names, empty values, sizes against the tier, and policies before anything is sent.

## Settings

F9 > Options > Plugins > Parameter Store, or the panel's Settings command. Kept in Habilis Terminal's plugin settings
(`plugin-settings\aws.ssm.json`), never credentials or values.

- **AWS profile** and **Region**: where the panel opens.
- **Regions offered when switching**.
- **Request timeout**.
- **AWS credentials file**: blank uses the standard `%USERPROFILE%\.aws\credentials` and `config`.

The account's own Parameter Store settings are under F9 > Parameter Store account settings:
- the default tier for new parameters;
- higher throughput: AWS charges for every request while it is on.

## Credentials and permissions

The plugin uses the standard AWS shared config and credentials files. This includes profiles that assume a role and
SSO profiles; run `aws sso login --profile <name>` first.

Credentials and decrypted values stay in memory. Nothing is written to disk or logs, except files you save with F5.

The plugin connects only to AWS Systems Manager, plus STS and SSO when a profile needs them. It sends nothing anywhere
else.

Required IAM permissions:

- `ssm:DescribeParameters` (listing, search)
- `ssm:GetParameters` (values; F3, F5)
- `ssm:PutParameter` (create, edit, restore, F5 into the panel)
- `ssm:DeleteParameters` (F8)
- `ssm:GetParameterHistory` (versions)
- `ssm:LabelParameterVersion` and `ssm:UnlabelParameterVersion` (labels)
- `ssm:ListTagsForResource`, `ssm:AddTagsToResource`, `ssm:RemoveTagsFromResource` (tags; F3 reads them)
- `ssm:GetServiceSetting` and `ssm:UpdateServiceSetting` (account settings)
- `kms:Decrypt` (reading SecureString values) and `kms:Encrypt` (writing them) on customer managed keys

A missing permission is reported by name, e.g. "Permission missing: ssm:PutParameter".

## Limits

- Opening a folder lists every parameter under it, at any depth. This lets the folders show their counts, and moving
  inside the folder needs no new request. At the root of an account with many thousands of parameters, the first
  listing can take a while. Ctrl+R reads again.
- A search runs over the whole account and keeps the results under the panel's folder. DescribeParameters cannot
  combine "name contains" with a path.
- Public parameters (`/aws/service/...`) and shared parameters from other accounts are not listed.
- F5 into the panel creates Standard-tier parameters from text files of at most 4 KB. Use Shift+F4 for larger values.
- Parameter Store cannot delete a single version; deleting a parameter deletes all its versions.

## Third-party components

AWS SDK for .NET (`AWSSDK.Core`, `AWSSDK.SimpleSystemsManagement`, `AWSSDK.SecurityToken`, `AWSSDK.SSO`,
`AWSSDK.SSOOIDC`), Apache License 2.0.

## Manual test plan (real account)

Use a test account, or names under `/habi-test`.

1. Open `ssm:<profile>/<region>/habi-test`. While nothing is under it, the panel shows the nearest folder (the top)
   with "Not found: /habi-test" in the status line. Make the folder with F7 (`habi-test`) and enter it.
2. Make a folder with F7: `app`. Enter it, and create these parameters with Shift+F4:
   - `/habi-test/app/url`: String, `https://example.com`;
   - `/habi-test/app/list`: StringList, `a,b,c`;
   - `/habi-test/app/secret`: SecureString with the default key, tags `team=test`;
   - `/habi-test/app/db/host`: String, `db.local`.
   
   `..`: `app` shows "4 parameters".
3. In `app`:
   - `secret` shows its value decrypted and is coloured;
   - F3 shows the KMS key and the tag;
   - Ctrl+2 shows type, tier, version and modified by.
4. F4 on `url`: change the value and clear nothing. It becomes version 2. Enter shows v1 and v2.
5. In the versions:
   - F4 on v1: add label `stable`;
   - F4 on v2: add `stable`. It moves from v1 to v2;
   - label `1bad` is refused with a message.
6. Restore on v1: version 3 has v1's value.
7. F4 on `url`:
   - set the tier to Advanced, expiration a day ahead, notify before `1 hours`. F3 shows the three policies;
   - edit it again and clear the policies. F3 shows none. The tier offers only Advanced.
8. Edit tags on `secret`: change `team`, add `env=dev`, then remove `env`. F3 shows each change.
9. Alt+F7 with type SecureString: only `/habi-test/app/secret`. `..` returns to the folder. Alt+F12 lists the search
   location, and it opens again.
10. F5 `app` to a local folder: `url`, `list`, `secret`, `db\host`, with the stored values. Change `url` locally and F5
    it back: it asks before overwriting, then writes version 4. A 5 KB file is refused.
11. `cd arn:aws:ssm:<region>:<account>:parameter/habi-test/app/url` opens `app` with the cursor on `url`. In the panel,
    `cd /habi-test/app/url`, `cd ../app` and Ctrl+G with `/habi-test/app/url` do the same in the panel's profile and
    region; Alt+F12 lists each place.
12. Account settings:
    - read the default tier;
    - change it to Advanced and back;
    - leave the throughput alone (it is charged).
13. Use a profile without `ssm:PutParameter`: Shift+F4 reports the missing permission, and listing still works.
14. F8 on `/habi-test`'s `app` folder: the second confirmation lists the parameters. Delete. Ctrl+R: empty.
