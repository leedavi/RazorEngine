$cache = 'D:\NEVOWEB\Websites_admin.nevoweb.com\602871526.nevoweb\Website\App_Data\RazorEngine\Cache'

if (-not (Test-Path -LiteralPath $cache -PathType Container)) {
    Write-Error "Cache folder not found: $cache"
    return
}

$before = @{}
Get-ChildItem -LiteralPath $cache -Filter '*.dll' -File -ErrorAction Stop | ForEach-Object {
    $before[$_.Name] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
}

if ($before.Count -eq 0) {
    Write-Warning 'No cached DLLs found. Display the page first, then run this script again.'
    return
}

Write-Host "Recorded $($before.Count) cached DLL(s)."
Read-Host 'Restart the app pool, display the page, then press Enter here'

$after = @{}
Get-ChildItem -LiteralPath $cache -Filter '*.dll' -File -ErrorAction Stop | ForEach-Object {
    $after[$_.Name] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
}

foreach ($name in ($before.Keys | Sort-Object)) {
    if (-not $after.ContainsKey($name)) {
        Write-Host "REMOVED:   $name"
    }
    elseif ($before[$name] -eq $after[$name]) {
        Write-Host "UNCHANGED: $name"
    }
    else {
        Write-Host "CHANGED:   $name"
    }
}
foreach ($name in ($after.Keys | Sort-Object)) {
    if (-not $before.ContainsKey($name)) {
        Write-Host "NEW:       $name"
    }
}