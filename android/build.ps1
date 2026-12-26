# Builds BetterLink.apk with the plain Android SDK tools (aapt2 + javac + d8 + apksigner) — no Gradle, no libraries.
# Usage: .\build.ps1 [-Install]   (-Install = adb install -r on the connected phone)
param([switch]$Install)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
$bt = Get-ChildItem (Join-Path $sdk 'build-tools') | Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty FullName
$platform = Join-Path $sdk 'platforms\android-36'
if (-not (Test-Path "$platform\android.jar")) {
    $platform = Get-ChildItem (Join-Path $sdk 'platforms') -Filter 'android-3*' | Sort-Object Name | Where-Object { Test-Path "$($_.FullName)\android.jar" } | Select-Object -Last 1 -ExpandProperty FullName
}
$jar = Join-Path $platform 'android.jar'
if (-not $env:JAVA_HOME) { $env:JAVA_HOME = 'C:\Program Files\Android\Android Studio\jbr' }
$java = Join-Path $env:JAVA_HOME 'bin'
$out = Join-Path $here 'build'
Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$out\res", "$out\gen", "$out\classes", "$out\dex" | Out-Null

Write-Host "build-tools: $bt`nplatform: $platform"
& "$bt\aapt2.exe" compile --dir (Join-Path $here 'res') -o "$out\res.zip"
if ($LASTEXITCODE) { throw 'aapt2 compile failed' }
& "$bt\aapt2.exe" link -o "$out\base.apk" -I $jar --manifest (Join-Path $here 'AndroidManifest.xml') `
    --java "$out\gen" --min-sdk-version 30 --target-sdk-version 34 --version-code 2 --version-name 1.0.2 "$out\res.zip"
if ($LASTEXITCODE) { throw 'aapt2 link failed' }

$srcs = (Get-ChildItem (Join-Path $here 'src'), "$out\gen" -Recurse -Filter *.java).FullName
$ErrorActionPreference = 'Continue'
& "$java\javac.exe" -nowarn --release 8 -classpath $jar -encoding UTF-8 -d "$out\classes" $srcs 2>&1 |
    ForEach-Object { "$_" } | Where-Object { $_ -notmatch 'warning|bootstrap' }
if ($LASTEXITCODE) { throw 'javac failed' }
$ErrorActionPreference = 'Stop'

$classes = (Get-ChildItem "$out\classes" -Recurse -Filter *.class).FullName
& "$bt\d8.bat" --release --min-api 30 --lib $jar --output "$out\dex" $classes
if ($LASTEXITCODE) { throw 'd8 failed' }

# add classes.dex to the apk, align, sign
python -c "import zipfile,sys; z=zipfile.ZipFile(sys.argv[1],'a'); z.write(sys.argv[2],'classes.dex'); z.close()" "$out\base.apk" "$out\dex\classes.dex"
& "$bt\zipalign.exe" -f -p 4 "$out\base.apk" "$out\aligned.apk"
if ($LASTEXITCODE) { throw 'zipalign failed' }
$ks = Join-Path $env:USERPROFILE '.android\debug.keystore'
if (-not (Test-Path $ks)) {
    New-Item -ItemType Directory -Force (Split-Path $ks) | Out-Null
    & "$java\keytool.exe" -genkeypair -keystore $ks -storepass android -keypass android -alias androiddebugkey `
        -keyalg RSA -keysize 2048 -validity 10000 -dname 'CN=Android Debug,O=Android,C=US' | Out-Null
}
$apk = Join-Path $here 'BetterLink.apk'
& "$bt\apksigner.bat" sign --ks $ks --ks-pass pass:android --key-pass pass:android --out $apk "$out\aligned.apk"
if ($LASTEXITCODE) { throw 'apksigner failed' }
Write-Host "Built $apk ($([math]::Round((Get-Item $apk).Length/1KB)) KB)"

if ($Install) {
    & "$sdk\platform-tools\adb.exe" install -r $apk
}
