# Tries the API of the File Manager against a NAS: signs in, browses, creates, renames, copies, deletes, signs out.
# It only writes in a folder it creates itself ("api-test-<time>") at the root of the location, and removes it.
#   .\docs\design\try-api.ps1 -Nas ursa -User admin [-Location /storage/data]
param(
    [Parameter(Mandatory)] [string] $Nas,
    [Parameter(Mandatory)] [string] $User,
    [string] $Location,
    [int] $Port = 32080
)
$ErrorActionPreference = 'Stop'
$api = "http://${Nas}:$Port/api/v1"
$headers = @{}

function Invoke-Api($Method, $Path, $Body) {
    $arguments = @{ Method = $Method; Uri = "$api$Path"; Headers = $headers }
    if ($Body) {
        $arguments.ContentType = 'application/json; charset=utf-8'
        $arguments.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 5))
    }
    Invoke-RestMethod @arguments
}

Invoke-Api GET '/info' | Format-List
$secure = Read-Host "Password of $User" -AsSecureString
$password = (New-Object Net.NetworkCredential('', $secure)).Password
$session = Invoke-Api POST '/session' @{ name = $User; password = $password; device = "try-api on $env:COMPUTERNAME" }
$headers.Authorization = "Bearer $($session.token)"
Write-Host "Signed in as $($session.name)."

$locations = Invoke-Api GET '/locations'
$locations | Format-Table location, name, kind, fileSystem
if (-not $Location) { $Location = ($locations | Where-Object kind -ne 'remote' | Select-Object -First 1).location }
if (-not $Location) { throw 'No volume to try on.' }
$place = [Uri]::EscapeDataString($Location)
$folder = "api-test-$(Get-Date -Format HHmmss)"
Write-Host "Trying in $Location/$folder"

Invoke-Api POST '/folders' @{ location = $Location; path = ''; name = $folder }
try {
    Invoke-Api POST '/folders' @{ location = $Location; path = $folder; name = 'first' }
    Invoke-Api POST '/items/rename' @{ location = $Location; path = "$folder/first"; name = 'renamed' }
    Invoke-Api POST '/jobs' @{ location = $Location; items = @(@{ path = "$folder/renamed" }); destLocation = $Location; destPath = $folder } | Format-Table
    Start-Sleep -Seconds 3
    Invoke-Api GET '/jobs' | Select-Object -First 3 | Format-Table id, state, destPath, message
    Invoke-Api GET "/items?location=$place&path=$folder" | Format-Table name, isFile, share
}
finally {
    Invoke-Api DELETE "/items?location=$place&path=$folder"
    Write-Host "$folder deleted."
}

Invoke-Api DELETE '/session'
try { Invoke-Api GET '/locations' | Out-Null; Write-Warning 'The token still works after signing out.' }
catch { Write-Host "After signing out the token is refused: $($_.Exception.Message)" }
