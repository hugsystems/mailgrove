<#
.SYNOPSIS
  Rebuilds tests/Mailgrove.Sources.Tests/TestData/mailgrove-sample.pst, the one PST fixture of the repo (invented data only).

.DESCRIPTION
  Uses classic Outlook through COM, and only in this way: an empty PST that is already mounted (found by its exact FilePath) is
  filled and then detached with RemoveStore. AddStoreEx is not used. No other store is changed, nothing is sent, Outlook is not
  restarted. The detached file is then checked and copied. Copy of the file is done after Outlook released it.
  All sender and recipient properties are set explicitly, so the current Windows/Outlook user does not end up in the file.
  Afterwards the file is checked for leftovers of the current user (user name, PC name, profile name, profile paths, Exchange
  addresses, non-example.com SMTP addresses). Only a clean file is copied to -Destination.

  Content (8 mails + 2 other items, dates in UTC):
    Inbox          4 mails: plain, attachment, umlauts, HTML
    Inbox/Projekt  2 mails: "Project kickoff" and its reply (In-Reply-To/References)
    Sent Items     2 mails (one with umlauts, one reply)
    Contacts       1 contact   (not a mail)
    Calendar       1 appointment (not a mail)

.PARAMETER Destination
  Target file. Default: the TestData folder of Mailgrove.Sources.Tests.

.PARAMETER StorePath
  Full path of an EMPTY PST that is already mounted in Outlook (create it once via Account Settings > Data Files > Add).
  The store is found only by this exact FilePath.

.PARAMETER ScratchDir
  Working folder for the attachment file (default: %TEMP%\mailgrove-sample-pst).

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-sample-pst.ps1
#>
[CmdletBinding()]
param(
    [string] $Destination,
    [string] $ScratchDir = (Join-Path ([IO.Path]::GetTempPath()) 'mailgrove-sample-pst'),
    [Parameter(Mandatory)] [string] $StorePath
)
$ErrorActionPreference = 'Stop'
if (-not $Destination) {
    $here = if ($PSScriptRoot) { $PSScriptRoot } elseif ($PSCommandPath) { Split-Path -Parent $PSCommandPath } else { Join-Path (Get-Location) 'tools' }
    $Destination = Join-Path $here '..\tests\Mailgrove.Sources.Tests\TestData\mailgrove-sample.pst'
}

# ---------------------------------------------------------------- the demo people and the mails
# Umlauts are written as tokens so the script stays pure ASCII: [ae] [oe] [ue] [ss] [Ae] [Oe] [Ue] [-]
function U([string] $t) {
    $t.Replace('[ae]', [string][char]0xE4).Replace('[oe]', [string][char]0xF6).Replace('[ue]', [string][char]0xFC).Replace('[ss]', [string][char]0xDF).
       Replace('[Ae]', [string][char]0xC4).Replace('[Oe]', [string][char]0xD6).Replace('[Ue]', [string][char]0xDC).Replace('[-]', [string][char]0x2013)
}

$alex  = @{ Name = 'Alex Meyer';     Mail = 'alex.meyer@example.com' }
$anna  = @{ Name = 'Anna Berger';    Mail = 'anna.berger@example.com' }
$erika = @{ Name = 'Erika Example';  Mail = 'erika.example@example.com' }

function Utc($s) { [DateTime]::SpecifyKind([DateTime]::ParseExact($s, 'yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture), 'Utc') }

$mails = @(
    @{ Folder = 'Inbox'; Id = 'status-2025-01'; Date = (Utc '2025-01-06 09:15'); From = $anna; To = @($alex); Cc = @($erika)
       Subject = 'Weekly status'
       Text = "Hi Alex,`r`n`r`nthis week: invoices checked, archive verified, nothing open.`r`n`r`nAnna" },
    @{ Folder = 'Inbox'; Id = 'report-2025-01'; Date = (Utc '2025-01-13 10:30'); From = $erika; To = @($alex)
       Subject = 'Quarterly report attached'
       Text = "Hello Alex,`r`n`r`nthe quarterly numbers are attached (invented values).`r`n`r`nErika"
       Attachment = 'quarterly-report.txt' },
    @{ Folder = 'Inbox'; Id = 'umlaut-2025-01'; Date = (Utc '2025-01-20 08:05'); From = $anna; To = @($alex)
       Subject = (U 'Gr[ue][ss]e aus K[oe]ln: [Ae]nderung der [Oe]ffnungszeiten')
       Text = (U "Hallo Alex,`r`n`r`ndie [Oe]ffnungszeiten [ae]ndern sich: Mo[-]Fr 9[-]17 Uhr, Sa geschlossen. Gr[ue][ss]e an die Gr[oe][ss]ere Runde!`r`n`r`nAnna") },
    @{ Folder = 'Inbox'; Id = 'notes-2025-02'; Date = (Utc '2025-02-03 14:45'); From = $erika; To = @($alex)
       Subject = 'Meeting notes'
       Html = '<html><body><h1>Meeting notes</h1><p>Decisions:</p><ul><li>Archive check on <b>Friday</b></li><li>Next meeting in two weeks</li></ul><p>Erika</p></body></html>' },
    @{ Folder = 'Inbox/Projekt'; Id = 'kickoff-2025-02'; Date = (Utc '2025-02-10 11:00'); From = $anna; To = @($alex, $erika)
       Subject = 'Project kickoff'
       Text = "Hi both,`r`n`r`nkickoff is on Thursday at 10:00. Please bring your questions.`r`n`r`nAnna" },
    @{ Folder = 'Inbox/Projekt'; Id = 'kickoff-reply-2025-02'; Date = (Utc '2025-02-11 09:20'); From = $erika; To = @($anna); Cc = @($alex)
       Subject = 'Re: Project kickoff'
       InReplyTo = 'kickoff-2025-02'; References = @('kickoff-2025-02')
       Html = '<html><body><p>Thursday works for me.</p><blockquote>kickoff is on Thursday at 10:00</blockquote></body></html>' },
    @{ Folder = 'Sent Items'; Id = 'thanks-2025-01'; Date = (Utc '2025-01-07 07:50'); From = $alex; To = @($anna)
       Subject = (U 'Danke f[ue]r die [Ue]bersicht')
       InReplyTo = 'status-2025-01'; References = @('status-2025-01')
       Text = (U "Hallo Anna,`r`n`r`nvielen Dank, das hilft mir sehr. Sch[oe]ne Gr[ue][ss]e`r`nAlex") },
    @{ Folder = 'Sent Items'; Id = 'agenda-2025-02'; Date = (Utc '2025-02-12 16:10'); From = $alex; To = @($anna, $erika)
       Subject = 'Agenda for Friday'
       Text = "Hi,`r`n`r`nagenda for Friday: 1. status, 2. archive check, 3. any other business.`r`n`r`nAlex" }
)

# ---------------------------------------------------------------- Outlook helpers
# MAPI property tags for PropertyAccessor
$PropTag = 'http://schemas.microsoft.com/mapi/proptag/0x'
function Set-Prop($obj, [string] $tag, $value) { $obj.PropertyAccessor.SetProperty($PropTag + $tag, $value) }
function Try-Prop($obj, [string] $tag, $value) { try { Set-Prop $obj $tag $value } catch { Write-Host "  (property $tag not writable: $($_.Exception.Message))" } }

$script:Store = $null
$DefaultFolders = @{ 'Inbox' = 6; 'Sent Items' = 5; 'Calendar' = 9; 'Contacts' = 10 }   # OlDefaultFolders
function Get-Folder($parent, [string] $path, [int] $itemType = 6) {   # Folders.Add takes OlDefaultFolders (6 = mail folder), not OlItemType
    $cur = $parent
    $first = $true
    foreach ($seg in $path.Split('/')) {
        $next = $null
        # Top level: use the store's own default folder (localized name), do not create a duplicate
        if ($first -and $DefaultFolders.ContainsKey($seg)) {
            try { $next = $script:Store.GetDefaultFolder($DefaultFolders[$seg]) } catch { $next = $null }
        }
        $first = $false
        if ($next) { $cur = $next; continue }
        foreach ($f in $cur.Folders) { if ($f.Name -eq $seg) { $next = $f; break } }
        if (-not $next) { $next = $cur.Folders.Add($seg, $itemType) }
        $cur = $next
    }
    return $cur
}

function Set-Identity($item, $from) {
    foreach ($t in '0C1A001F', '0042001F') { Set-Prop $item $t $from.Name }      # sender / sent-representing name
    foreach ($t in '0C1F001F', '0065001F') { Set-Prop $item $t $from.Mail }      # ... address
    foreach ($t in '0C1E001F', '0064001F') { Set-Prop $item $t 'SMTP' }          # ... address type
    foreach ($t in '3FFA001F', '3FF8001F') { try { Set-Prop $item $t $from.Name } catch { } }   # last modifier / creator name
}

function Add-Recipient($item, $person, [int] $type) {
    $r = $item.Recipients.Add(('{0} <{1}>' -f $person.Name, $person.Mail))
    $r.Type = $type
    # Recipient properties are often read-only; the "Name <address>" form already carries both values.
    foreach ($kv in @(@('3001001F', $person.Name), @('3003001F', $person.Mail), @('3002001F', 'SMTP'))) { try { Set-Prop $r $kv[0] $kv[1] } catch { } }
    $null = $r.Resolve()
    Write-Host ("  recipient: {0} / {1} / {2}" -f $r.Name, $r.Address, $r.AddressEntry.Type)
}

function Format-Addr($p) { '{0} <{1}>' -f $p.Name, $p.Mail }

# ---------------------------------------------------------------- scratch file
New-Item -ItemType Directory -Force -Path $ScratchDir | Out-Null
$pst = $StorePath
$attDir = Join-Path $ScratchDir 'att'
New-Item -ItemType Directory -Force -Path $attDir | Out-Null
Set-Content -Path (Join-Path $attDir 'quarterly-report.txt') -Encoding ASCII -Value @(
    'Quarterly report (invented values)', 'Q1: 120', 'Q2: 135', 'Q3: 150', 'Q4: 160')

# ---------------------------------------------------------------- build through Outlook
$ol = New-Object -ComObject Outlook.Application
$ns = $ol.Session
$root = $null
$failed = $false
try {
    # Find the mounted store ONLY by its exact file path; every other store is left alone.
    foreach ($s in $ns.Stores) {
        $fp = $null
        try { $fp = $s.FilePath } catch { }
        if ($fp -and $fp -ieq $StorePath) { $script:Store = $s; $root = $s.GetRootFolder(); break }
    }
    if (-not $root) { throw "No mounted store with FilePath '$StorePath' found. Nothing was changed." }
    $root.Name = 'Mailgrove Sample'

    $null = Get-Folder $root 'Inbox'
    $null = Get-Folder $root 'Inbox/Projekt'
    $null = Get-Folder $root 'Sent Items'

    # Idempotent: remove what an earlier (failed) run left in this store's own folders, then empty its Deleted Items.
    function Clear-Folder($f) {
        for ($i = $f.Items.Count; $i -ge 1; $i--) { $f.Items.Item($i).Delete() }
    }
    foreach ($p in 'Inbox', 'Inbox/Projekt', 'Sent Items') { Clear-Folder (Get-Folder $root $p) }
    foreach ($p in @(@('Contacts', 10), @('Calendar', 9))) { Clear-Folder (Get-Folder $root $p[0] $p[1]) }
    try { Clear-Folder $script:Store.GetDefaultFolder(3) } catch { }   # Deleted Items of THIS store

    foreach ($m in $mails) {
        $folder = Get-Folder $root $m.Folder
        $item = $folder.Items.Add(0)   # olMailItem: a draft inside the new PST, never sent
        $item.Subject = $m.Subject
        if ($m.Html) { $item.HTMLBody = $m.Html } else { $item.Body = $m.Text }
        foreach ($p in $m.To) { Add-Recipient $item $p 1 }
        foreach ($p in $m.Cc) { Add-Recipient $item $p 2 }
        if ($m.Attachment) { $null = $item.Attachments.Add((Join-Path $attDir $m.Attachment)) }
        Set-Identity $item $m.From

        $msgId = "<$($m.Id)@example.com>"
        $headers = @(
            "Received: from mail.example.com (mail.example.com [192.0.2.10]) by mx.example.com with ESMTPS; $($m.Date.ToString('ddd, dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)) +0000",
            "From: $(Format-Addr $m.From)",
            "To: $(($m.To | ForEach-Object { Format-Addr $_ }) -join ', ')")
        if ($m.Cc) { $headers += "Cc: $(($m.Cc | ForEach-Object { Format-Addr $_ }) -join ', ')" }
        $headers += "Date: $($m.Date.ToString('ddd, dd MMM yyyy HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)) +0000"
        $headers += "Message-ID: $msgId"
        Try-Prop $item '1035001F' $msgId
        if ($m.InReplyTo) {
            $headers += "In-Reply-To: <$($m.InReplyTo)@example.com>"
            $headers += "References: $(($m.References | ForEach-Object { "<$_@example.com>" }) -join ' ')"
            Try-Prop $item '1042001F' "<$($m.InReplyTo)@example.com>"
            Try-Prop $item '1039001F' (($m.References | ForEach-Object { "<$_@example.com>" }) -join ' ')
        }
        Try-Prop $item '007D001F' (($headers -join "`r`n") + "`r`n")
        Try-Prop $item '00390040' $m.Date          # submit time
        Try-Prop $item '0E060040' $m.Date          # delivery time
        $item.Save()
        # Outlook stamps the last modifier on every save: set it again afterwards.
        Set-Identity $item $m.From
        $item.Save()
        $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($item)
    }

    # Items that are not mails
    $contacts = Get-Folder $root 'Contacts' 10
    $c = $contacts.Items.Add(2)   # olContactItem
    $c.FullName = $erika.Name
    $c.Email1AddressType = 'SMTP'
    $c.Email1Address = $erika.Mail
    $c.CompanyName = 'Example Ltd.'
    $c.Save(); $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($c)

    $calendar = Get-Folder $root 'Calendar' 9
    $a = $calendar.Items.Add(1)   # olAppointmentItem
    $a.Subject = 'Team lunch'
    $a.Location = 'Kantine'
    $a.Start = [DateTime]::new(2025, 2, 14, 12, 0, 0)
    $a.Duration = 60
    $a.Body = 'Lunch with Anna and Erika.'
    Set-Identity $a $alex
    $a.Save()
    Set-Identity $a $alex
    $a.Save()
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($a)
}
catch {
    # keep the store mounted on errors so the state can be inspected; report where it failed
    Write-Host "FAILED at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
    Write-Host $_.ScriptStackTrace
    $failed = $true
    throw
}
finally {
    if ($root -and -not $failed) {
        try { $ns.RemoveStore($root) } catch { Write-Warning "RemoveStore failed: $($_.Exception.Message)" }
        $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($root)
    }
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($ns)
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($ol)
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
}

# wait until Outlook has let go of the file
for ($i = 0; $i -lt 60; $i++) {
    try { [IO.File]::Open($pst, 'Open', 'ReadWrite', 'None').Dispose(); break } catch { Start-Sleep -Milliseconds 500 }
}

# ---------------------------------------------------------------- check for leftovers of the current user
function Get-Strings([byte[]] $bytes) {
    $ascii = [Text.Encoding]::GetEncoding(28591).GetString($bytes)
    $s = [Collections.Generic.List[string]]::new()
    foreach ($m in [regex]::Matches($ascii, '[\x20-\x7E]{4,}')) { $s.Add($m.Value) }
    # UTF-16LE: decode at both byte alignments
    foreach ($off in 0, 1) {
        $len = (($bytes.Length - $off) -shr 1) * 2
        $txt = [Text.Encoding]::Unicode.GetString($bytes, $off, $len)
        foreach ($m in [regex]::Matches($txt, '[\x20-\x7E]{4,}')) { $s.Add($m.Value) }
    }
    return $s
}

$bytes = [IO.File]::ReadAllBytes($pst)
$strings = Get-Strings $bytes
$profileName = try { (Get-ItemProperty 'HKCU:\Software\Microsoft\Office\16.0\Outlook' -ErrorAction Stop).DefaultProfile } catch { $null }
$terms = @($env:USERNAME, $env:COMPUTERNAME, $env:USERDOMAIN, $profileName, 'C:\Users\', '/o=', 'EX:') | Where-Object { $_ -and $_.Length -ge 3 } | Select-Object -Unique
$problems = @()
foreach ($t in $terms) {
    $n = @($strings | Where-Object { $_.IndexOf($t, [StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count
    if ($n -gt 0) { $problems += "'$t': $n hit(s)" }
}
$foreign = @($strings | ForEach-Object { [regex]::Matches($_, '(?i)SMTP:([^\s\x00]+)') } | ForEach-Object { $_.Groups[1].Value } |
    Where-Object { $_ -notmatch '(?i)@([a-z0-9-]+\.)*example\.com$' } | Select-Object -Unique)
if ($foreign) { $problems += "SMTP addresses outside example.com: $($foreign -join ', ')" }
if ($problems) { throw "The sample PST still holds personal data, it was NOT copied to the repo:`n  $($problems -join "`n  ")`nFile kept for inspection: $pst" }

$dest = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
Copy-Item $pst $dest -Force
Write-Host "OK: $dest ($((Get-Item $dest).Length) bytes). Run the privacy checks of the brief before committing."
