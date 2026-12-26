# SCCM Configuration Item - DISCOVERY script.
# Returns 'Compliant' when the AIOpsReader JEA endpoint is registered AND everything that makes
# it up is the version of this repo, otherwise 'NonCompliant':
#   * the deployed role capability (AIOpsReader.psrc) is byte-identical;
#   * the session configuration WinRM uses for the endpoint is AIOpsReader.pssc, with a principal
#     filled in. The registered file itself is read, so an endpoint that was registered by hand
#     or edited afterwards is noticed as well;
#   * the version of Register-AIOpsReader.ps1 that last ran to its end here is the current one.
# Existence alone is not enough: these files are the security boundary, so a tightened (or
# tampered) one must redeploy on every server, which only a content check can trigger. An
# existence check reports Compliant forever and the old, more permissive one stays in place.
# The principal is not compared: this script does not know it.
# Domain controllers are out of scope by policy and report 'Compliant' so no remediation
# is ever triggered on them (the register script refuses DCs as well).
# Run as SYSTEM (Get-PSSessionConfiguration requires elevation). Windows PowerShell 5.1.
# Exactly one value is written to stdout on every path (SCCM reads compliance from stdout).
$ErrorActionPreference = 'SilentlyContinue'
# The preference does not cover terminating errors when the caller has a try block around this
# script, and a damaged or missing registered file causes them. After such an error the script goes
# on with its last line, so a value is written in any case.
trap { continue }

# SHA256 of the three files in deploy/jea as shipped in this repo.
# REGENERATE A VALUE WHENEVER ITS FILE CHANGES, in the same commit - otherwise the baseline
# reports Compliant on servers still running the previous version:
#     Get-FileHash deploy\jea\AIOpsReader.ps*, deploy\jea\Register-AIOpsReader.ps1 | Format-List Path, Hash
# The remediation script stages the files from the UNC content source, so the expected values
# cannot be read from there at discovery time; they are embedded here on purpose.
$expectedPsrcHash     = '201B5FED57B63AA04FF8FFCBE1AA3391BB0A75EE256BAFB84F645CC3E5404BB6'
$expectedPsscHash     = 'FBE50E64E432FB9112723478918A0FE5F60D27800BF65EE565C2201C18FA162D'
$expectedRegisterHash = '9A683A6851537130F19F112006485793BF26B39CAC9D2D0CCB6A28240EA1A182'

$result = 'NonCompliant'

if ((Get-CimInstance Win32_OperatingSystem).ProductType -eq 2) {
    $result = 'Compliant'   # DC: out of scope, never remediate
} else {
    $endpoint   = Get-PSSessionConfiguration -Name 'AIOpsReader'
    $modulePath = Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules\AIOpsJea'

    # Whatever is missing or unreadable below leaves its value empty, and empty never matches.
    # Get-FileHash is a script function, which does not see the preference set above.
    if ($endpoint -and $endpoint.ConfigFilePath) {
        $psrcHash = (Get-FileHash -LiteralPath (Join-Path $modulePath 'RoleCapabilities\AIOpsReader.psrc') -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash

        # Undo what the register script did to the template: Set-Content added a BOM and a line
        # end, and the principal took the place of the quoted placeholder. Only a line that is
        # nothing but a quoted key opening a table is touched, so a second role definition, or
        # anything else that differs, changes the hash. A doubled apostrophe belongs to the key.
        $registered = [string](Get-Content -LiteralPath $endpoint.ConfigFilePath -Raw -Encoding UTF8)
        $template   = $registered.Replace("`r`n", "`n").TrimEnd() + "`n"
        $template   = $template -replace "(?m)^( *)'(?:[^'=\n]|'')+'( *= *@\{)$", '$1''__AIOPS_PRINCIPAL__''$2'
        $psscStream = New-Object System.IO.MemoryStream (, [System.Text.Encoding]::UTF8.GetBytes($template))
        $psscHash   = (Get-FileHash -InputStream $psscStream -Algorithm SHA256).Hash

        $registerHash = Get-Content -LiteralPath (Join-Path $modulePath 'AIOpsReader.registered') -TotalCount 1

        # Ordinal compare: hex digests must never go through the current culture's casing
        # rules (Turkish-locale I/i would break a culture-sensitive comparison).
        if ([string]::Equals("$psrcHash $psscHash $registerHash", "$expectedPsrcHash $expectedPsscHash $expectedRegisterHash", [System.StringComparison]::OrdinalIgnoreCase)) {
            $result = 'Compliant'
        }
    }
}

$result
