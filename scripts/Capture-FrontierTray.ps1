param(
    [Parameter(Mandatory=$true)][string]$ProbeExe,
    [Parameter(Mandatory=$true)][string]$EvidenceDirectory,
    [ValidateSet('Light','Dark')][string]$Theme='Dark'
)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $ProbeExe).Path
if([IO.Path]::GetFileName($exe) -ne 'Vesper.StartupProbe.exe'){throw 'Require isolated native startup probe.'}
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $evidence){throw 'Choose a new evidence directory.'}
[IO.Directory]::CreateDirectory($evidence) | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class FrontierFrameObserver
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L,T,R,B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X,Y; public POINT(int x,int y){X=x;Y=y;} }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w,out uint pid);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr w,out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr w,ref POINT p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr w,uint flags);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    sealed class Frame : IDisposable {
        public int Burst; public double Ms; public Bitmap Image;
        public void Dispose(){Image.Dispose();}
    }

    // Capture the actual screen, never PrintWindow or DrawToBitmap.
    // Only the foreground test process's client header/toolbar/first rows
    // are eligible. Reject geometry if any sampled point belongs to another
    // top-level window. No desktop/other application recording.
    static bool Eligible(Process p,out Rectangle crop)
    {
        crop=Rectangle.Empty;
        IntPtr h=GetForegroundWindow();
        uint pid;
        if(h==IntPtr.Zero || GetWindowThreadProcessId(h,out pid)==0 || pid!=(uint)p.Id ||
            !IsWindowVisible(h) || IsIconic(h))return false;
        RECT r;
        if(!GetClientRect(h,out r))return false;
        int width=Math.Min(r.R-r.L,1600),height=Math.Min(r.B-r.T,240);
        if(width<500 || height<180)return false;
        POINT origin=new POINT(0,0);
        if(!ClientToScreen(h,ref origin))return false;
        crop=new Rectangle(origin.X+4,origin.Y+4,width-8,height-8);
        for(int y=0;y<3;y++)for(int x=0;x<3;x++)
        {
            POINT point=new POINT(crop.Left+2+x*(crop.Width-5)/2,crop.Top+2+y*(crop.Height-5)/2);
            if(GetAncestor(WindowFromPoint(point),2)!=h)return false;
        }
        return true;
    }

    public static string Observe(Process p,string output,Stopwatch clock,int timeoutSeconds)
    {
        var frames=new List<Frame>();
        IntPtr previous=SetThreadDpiAwarenessContext(new IntPtr(-4));
        int burst=0, captured=0, burstFrames=0, rejected=0;
        double lastEligible=-1000, firstEligible=0, lastCapture=0;
        bool timedOut=false;
        try {
            while(!p.HasExited)
            {
                double now=clock.Elapsed.TotalMilliseconds;
                if(now>timeoutSeconds*1000){timedOut=true;break;}
                Rectangle crop;
                if(!Eligible(p,out crop)){rejected++;Thread.Sleep(2);continue;}
                if(now-lastEligible>100)
                {
                    burst++;burstFrames=0;firstEligible=now;lastCapture=-1000;
                }
                lastEligible=now;
                if(burst>8 || burstFrames>=12 || now-lastCapture<7){Thread.Sleep(2);continue;}
                Bitmap bmp=new Bitmap(crop.Width,crop.Height,PixelFormat.Format24bppRgb);
                try {
                    using(Graphics g=Graphics.FromImage(bmp))
                        g.CopyFromScreen(crop.Location,Point.Empty,crop.Size,CopyPixelOperation.SourceCopy);
                    Rectangle verify;
                    if(!Eligible(p,out verify) || verify!=crop){bmp.Dispose();Thread.Sleep(1);continue;}
                    frames.Add(new Frame{Burst=burst,Ms=now-firstEligible,Image=bmp});
                    captured++;burstFrames++;lastCapture=now;
                } catch {bmp.Dispose();throw;}
                Thread.Sleep(1);
            }
            // Compact contact sheets, plus earliest and last frame per
            // visible burst at original captured resolution.
            using(var csv=new StreamWriter(Path.Combine(output,"frames.csv")))
            {
                csv.WriteLine("burst,ms_after_first_eligible_capture,frame");
                foreach(Frame f in frames)
                    csv.WriteLine(string.Format(CultureInfo.InvariantCulture,"{0},{1:F3},{2}",f.Burst,f.Ms,frames.IndexOf(f)));
            }
            for(int b=1;b<=burst && b<=8;b++)
            {
                var group=frames.FindAll(f=>f.Burst==b);
                if(group.Count==0)continue;
                int tileW=500,tileH=Math.Max(90,group[0].Image.Height*tileW/group[0].Image.Width);
                int rows=(group.Count+1)/2;
                using(Bitmap sheet=new Bitmap(tileW*2,(tileH+23)*rows))
                using(Graphics g=Graphics.FromImage(sheet))
                using(Font font=new Font("Segoe UI",9))
                {
                    g.Clear(Color.FromArgb(28,28,28));
                    for(int i=0;i<group.Count;i++)
                    {
                        Frame f=group[i];int x=i%2*tileW,y=i/2*(tileH+23);
                        g.DrawString(string.Format(CultureInfo.InvariantCulture,"Burst {0} / +{1:F1} ms",b,f.Ms),font,Brushes.White,x+4,y+3);
                        g.DrawImage(f.Image,new Rectangle(x,y+23,tileW,tileH));
                    }
                    sheet.Save(Path.Combine(output,"burst-"+b.ToString("D2")+".png"),ImageFormat.Png);
                }
                group[0].Image.Save(Path.Combine(output,"first-"+b.ToString("D2")+".png"),ImageFormat.Png);
                if(group.Count>1)group[group.Count-1].Image.Save(Path.Combine(output,"last-"+b.ToString("D2")+".png"),ImageFormat.Png);
            }
            return string.Format(CultureInfo.InvariantCulture,"FRAME_OBSERVER eligibleBursts={0} capturedFrames={1} timedOut={2} rejectedSamples={3}",burst,captured,timedOut,rejected);
        } finally {
            foreach(Frame f in frames)f.Dispose();
            if(previous!=IntPtr.Zero)SetThreadDpiAwarenessContext(previous);
        }
    }
}
'@
$root=Join-Path ([IO.Path]::GetTempPath()) ('vesper-startup-qa-agentb-visual-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$p=$null
try {
    & $exe --seed-populated $root
    if($LASTEXITCODE -ne 0){throw 'Fixture seed failed.'}
    $mode=if($Theme -eq 'Dark'){'--visual-tray-dark'}else{'--visual-tray'}
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=$exe
    $info.Arguments=('{0} "{1}"' -f $mode,$root)
    $info.WorkingDirectory=[IO.Path]::GetDirectoryName($exe)
    $info.UseShellExecute=$false
    $info.CreateNoWindow=$true
    $info.RedirectStandardOutput=$true
    $info.RedirectStandardError=$true
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $p=[Diagnostics.Process]::Start($info)
    if($null -eq $p){throw 'Probe failed to launch.'}
    $out=$p.StandardOutput.ReadToEndAsync()
    $err=$p.StandardError.ReadToEndAsync()
    $result=[FrontierFrameObserver]::Observe($p,$evidence,$watch,165)
    if(-not $p.WaitForExit(10000)){throw 'Probe timeout.'}
    $code=$p.ExitCode
    [IO.File]::WriteAllText((Join-Path $evidence 'probe.log'),$out.GetAwaiter().GetResult())
    [IO.File]::WriteAllText((Join-Path $evidence 'probe.stderr.log'),$err.GetAwaiter().GetResult())
    $result | Set-Content -LiteralPath (Join-Path $evidence 'observer.txt')
    Write-Output $result
    Write-Output ('PROBE_EXIT='+$code)
    if($code -ne 0){throw 'Probe failed.'}
    if(-not ((Get-Content -LiteralPath (Join-Path $evidence 'probe.log')) -contains 'TRAY_SOAK verified=true')){throw 'Lifecycle completion missing.'}
} finally {
    if($null -ne $p){if(-not $p.HasExited){$p.Kill();$p.WaitForExit()};$p.Dispose()}
    if([IO.Directory]::Exists($root)){Remove-Item -LiteralPath $root -Recurse -Force}
}
