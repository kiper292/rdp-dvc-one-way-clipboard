# Builds into bin\ with the compiler that ships with Windows.
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = $PSScriptRoot
$refs = '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
New-Item -ItemType Directory -Force "$root\bin" | Out-Null
$library = @((Get-ChildItem "$root\src\*.cs" -Exclude Program.cs).FullName)
$tests = @((Get-ChildItem "$root\tests\*.cs" -Exclude Live.cs, DownloadTest.cs).FullName)
$failed = $false
& $csc /nologo /warn:4 /target:winexe /platform:x64 "/out:$root\bin\clip-receiver.exe" $refs "$root\src\*.cs" "$root\shared\*.cs"
if ($LASTEXITCODE) { $failed = $true }
# x64, not the default AnyCPU: its header says 32-bit, so COM waits for a 32-bit server and never
# sees the 64-bit process that runs.
& $csc /nologo /warn:4 /target:winexe /platform:x64 "/out:$root\bin\clip-plugin.exe" $refs "$root\plugin\*.cs" "$root\shared\*.cs"
if ($LASTEXITCODE) { $failed = $true }
& $csc /nologo /warn:4 /target:exe /main:Tests "/out:$root\bin\tests.exe" $refs $library "$root\shared\*.cs" "$root\plugin\*.cs" $tests
if ($LASTEXITCODE) { $failed = $true }
& $csc /nologo /warn:4 /target:exe /platform:x64 /main:DownloadTest "/out:$root\bin\download-test.exe" $refs $library "$root\shared\*.cs" "$root\tests\DownloadTest.cs"
if ($LASTEXITCODE) { $failed = $true }
& $csc /nologo /warn:4 /target:exe /platform:x64 /main:Live "/out:$root\bin\live.exe" $refs "$root\tests\Live.cs" "$root\plugin\*.cs" "$root\shared\*.cs"
if ($LASTEXITCODE) { $failed = $true }
if ($failed) { 'BUILD FAILED'; exit 1 }
'build ok'
