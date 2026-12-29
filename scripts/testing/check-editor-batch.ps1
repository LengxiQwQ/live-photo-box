# Run in a fresh PowerShell 7.6+ process after a Debug x64 desktop build.
# FFmpeg generates synthetic fixtures and independently reads the output.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Resolve-Path "$PSScriptRoot/../.."
$dll = Get-Item "$root/LivePhotoBox/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/LivePhotoBox.dll"
$bin = $dll.DirectoryName
$env:PATH = "$bin;$env:PATH"
[void][Reflection.Assembly]::LoadFrom("$bin/LivePhotoBox.Core.dll")
[void][Reflection.Assembly]::LoadFrom($dll.FullName)
Add-Type -ReferencedAssemblies $dll.FullName -TypeDefinition @'
public class BatchCheck : LivePhotoBox.Services.IEditExportProgressNotifier {
    public string Error;
    public bool Done;
    public void NotifyBegin(string text,string prefix) {}
    public void NotifyProgress(int done,int count) {}
    public void NotifyComplete(string text,string dir) => Done = true;
    public void NotifyFailure(string text,string error,string dir) => Error = text + error;
    public void NotifyWarning(string text,string dir) => Error = text;
    public void NotifyGuardError(string text) => Error = text;
    public void NotifyFinalize() {}
}
'@
$service = [LivePhotoBox.Services.EditExportService]::new()
$method = $service.GetType().GetMethod('ExportBatchFramesAsync',[Reflection.BindingFlags]'NonPublic,Instance')
$frames = [LivePhotoBox.Models.TimelineFrame[]]@([LivePhotoBox.Models.TimelineFrame]::new(),[LivePhotoBox.Models.TimelineFrame]::new())
$frames[1].FrameIndex = 1
$frames[1].TimestampUs = 100000
function Test-FrameExport($name, $doc, $draft, $video, $scope, $count) {
    $status = [BatchCheck]::new()
    $target = "$work/$name"
    $choice = [Enum]::Parse($method.GetParameters()[-1].ParameterType.GetGenericArguments()[0],$scope)
    $task = $method.Invoke($service,@($doc,$draft,$frames,$video,$status,$null,$null,$target,'.jpg',[Threading.CancellationToken]::None,$choice))
    $task.GetAwaiter().GetResult() | Out-Null
    if (!$status.Done -or $status.Error) { throw "$name failed $($status.Error)" }
    $files = @(Get-ChildItem $target -Filter '*.jpg' | Sort-Object Name)
    if ($files.Count -ne $count) { throw "$name exported $($files.Count) instead of $count" }
    foreach ($file in $files) {
        $size = ffprobe -v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0 $file.FullName
        if ($size -ne '160,96') { throw "$name unexpected size $size" }
    }
    Write-Host "$name passed ($count frames)"
}
$work = Join-Path $root ".ai-tmp/batch-check-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $a = "$work/a.jpg"
    $b = "$work/b.jpg"
    $v = "$work/v.mp4"
    ffmpeg -loglevel error -f lavfi -i 'testsrc2=s=160x96:r=10' -frames:v 2 -c:v libx264 -pix_fmt yuv420p $v
    ffmpeg -loglevel error -i $v -frames:v 1 $a
    ffmpeg -loglevel error -f lavfi -i 'color=blue:s=160x96' -frames:v 1 $b
    $images = [LivePhotoBox.Models.EditDocument]::FromImageSequence([string[]]@($a,$b))
    $source = [LivePhotoBox.Models.EditDocument]::FromVideo($v,160,96,0.2,10)
    $empty = [LivePhotoBox.Models.EditDraftState]::new()
    $replacedFrame = [LivePhotoBox.Models.TimelineVideoClip]::CreateExternalImage($b, 100000)
    $edited = $empty.WithRotationDelta(90).WithToggleFlipHorizontal().WithTimelineClips($empty.VideoClips.Add($replacedFrame), $empty.AudioClips)
    Test-FrameExport images $images $edited $null AllRawFrames 2
    $pictures = @(Get-ChildItem "$work/images" | Sort-Object Name)
    foreach ($i in 0,1) {
        $expected = ffmpeg -v error -i @($a,$b)[$i] -f md5 -
        $actual = ffmpeg -v error -i $pictures[$i].FullName -f md5 -
        if ($expected -ne $actual) { throw "Image $i changed or out of order" }
    }
    Test-FrameExport original $source $edited $v AllRawFrames 2
    Test-FrameExport baseline $source $empty $v AllRawFrames 2
    foreach ($file in Get-ChildItem "$work/baseline") {
        if ((Get-FileHash $file.FullName).Hash -ne (Get-FileHash "$work/original/$($file.Name)").Hash) { throw 'Original changed' }
    }
    $clip = [LivePhotoBox.Models.TimelineVideoClip]::CreateSource(50000,200000,200000)
    $cut = $empty.WithTimelineClips($empty.VideoClips.Add($clip),$empty.AudioClips)
    Test-FrameExport partial $source $cut $v ActiveEditedFrames 2
    $external = [LivePhotoBox.Models.TimelineVideoClip]::CreateExternalVideo($v,200000,50000,200000)
    $inserted = $empty.WithTimelineClips($empty.VideoClips.Add($external),$empty.AudioClips)
    Test-FrameExport external $source $inserted $v ActiveEditedFrames 2
    $boundaryClip = [LivePhotoBox.Models.TimelineVideoClip]::CreateSource(50000,100000,200000)
    $boundaryDraft = $empty.WithTimelineClips($empty.VideoClips.Add($boundaryClip), $empty.AudioClips)
    Test-FrameExport boundary $source $boundaryDraft $v ActiveEditedFrames 1
} finally {
    $service.Dispose()
    if ((Split-Path $work) -eq (Join-Path $root '.ai-tmp') -and (Split-Path $work -Leaf) -match '^batch-check-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}

