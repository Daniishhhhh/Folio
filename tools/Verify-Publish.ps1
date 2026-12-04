param(
  [Parameter(Mandatory = $true)]
  [string]$PublishDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PublishDir)) {
  throw "Publish directory does not exist: $PublishDir"
}

$forbiddenAssemblies = @(
  'System.Net.Http.dll',
  'System.Net.WebClient.dll',
  'System.Net.Sockets.dll',
  'Microsoft.Web.WebView2.Core.dll',
  'Microsoft.Web.WebView2.WinForms.dll',
  'Microsoft.Web.WebView2.Wpf.dll'
)

foreach ($dll in $forbiddenAssemblies) {
  $candidate = Join-Path -Path $PublishDir -ChildPath $dll
  if (Test-Path -LiteralPath $candidate) {
    Write-Warning "Found unexpected framework/native DLL in publish folder: $dll (verify only if self-contained runtime includes unused BCL assemblies; app IL references must remain zero)."
  }
}

$exe = Join-Path -Path $PublishDir -ChildPath 'Folio.App.exe'
if (-not (Test-Path -LiteralPath $exe)) {
  throw "Expected executable missing: $exe"
}

Write-Host "Publish verification completed for $PublishDir"
