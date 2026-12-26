using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using CsHighlights;
using Microsoft.Win32.SafeHandles;
const string mock="libMockAudio.so";
NativeLibrary.SetDllImportResolver(typeof(GameAudio).Assembly, (path, _, _) => path=="Mmdevapi.dll" ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,mock)):0);
[DllImport(mock)] static extern nint EventHandle(double now);
[DllImport(mock)] static extern int TestStatus();
var audio = (GameAudio) RuntimeHelpers.GetUninitializedObject(typeof(GameAudio));
const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
int count=0;
double time=0;
var callback=new Action<double,ReadOnlyMemory<byte>>((ts,data)=>{
    if(data.Length!=1920 || data.Span.ContainsAnyExcept((byte)new int[]{1,0,3}[count]))throw new Exception("PCM");
    if(Math.Abs(ts-time-.01*count)>1e-5)throw new Exception($"timestamps {ts},{time},{count}");
    Console.WriteLine($"packet {count}: {ts-time:n6}, byte {data.Span[0]}");
    if(++count==3)typeof(GameAudio).GetField("_stopping",flags)!.SetValue(audio,true);
});
var ready=new Action<string>(s=>{
    Console.WriteLine(s);
    time=Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
    using var proxy=new AutoResetEvent(false);
    proxy.SafeWaitHandle=new SafeWaitHandle(EventHandle(time),false);
    proxy.Set();
});
var capture=typeof(GameAudio).GetMethod("Capture",flags)!;
try{
   capture.Invoke(audio,new object[]{500,callback,ready});
   throw new Exception("activation failure expected");
} catch(TargetInvocationException ex) when(ex.InnerException?.HResult==unchecked((int)0x80004005)){Console.WriteLine("error path passed");}
Thread.Sleep(50);
if(TestStatus()!=1)throw new Exception("Failure cleanup");
capture.Invoke(audio,new object[]{499,callback,ready});
if(TestStatus()!=1||count!=3)throw new Exception("Success cleanup");
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
if (TestStatus() != 1) throw new Exception("COM object released twice");
