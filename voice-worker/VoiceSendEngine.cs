using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using NAudio.CoreAudioApi;
using NAudio.Wave;
namespace WeBridgeVoice;
public static class VoiceSendEngine
{
 public static Uri Endpoint(string address) {
  if(!Uri.TryCreate(address,UriKind.Absolute,out var u)||u.UserInfo.Length>0||!(u.Scheme=="https"||(u.Scheme=="http"&&u.IsLoopback))) throw new ArgumentException("请输入完整 HTTPS 合成地址，本地接口允许 HTTP"); return u;
 }
 public static double ValidateWave(string file) {
  using var w=new WaveFileReader(file);var n=w.TotalTime.TotalSeconds;
  if(!double.IsFinite(n)||w.Length<=0)throw new InvalidDataException("合成接口返回了空音频或异常音频");
  if(n<1)throw new ArgumentException($"合成音频实际只有 {n:F2} 秒，需达到 1 秒才能发送");
  if(n>55)throw new ArgumentException($"合成音频实际为 {n:F2} 秒，超过 55 秒发送上限，请缩短回复");
  return n;
 }
 public static async Task Generate(string address,string key,string model,string voice,string text,string file,CancellationToken ct) {
  using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(90));ct=deadline.Token;
  if(string.IsNullOrWhiteSpace(text)||text.Length>1000)throw new ArgumentException("请输入 1～1000 字");
  if(string.IsNullOrWhiteSpace(model)||string.IsNullOrWhiteSpace(voice))throw new ArgumentException("模型和音色 ID 不能为空");
  using var h=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(90)};
  using var q=new HttpRequestMessage(HttpMethod.Post,Endpoint(address)); if(!string.IsNullOrWhiteSpace(key))q.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key.Trim());
  q.Content=new StringContent(JsonSerializer.Serialize(new{model,voice,input=text,response_format="wav"}),Encoding.UTF8,"application/json");
  using var r=await h.SendAsync(q,HttpCompletionOption.ResponseHeadersRead,ct); if(!r.IsSuccessStatusCode)throw new Exception("合成接口 HTTP "+(int)r.StatusCode+"，请检查独立 Key、地址和模型");
  using var s=await r.Content.ReadAsStreamAsync(ct);
  using(var f=new FileStream(file,FileMode.CreateNew,FileAccess.Write)){var b=new byte[16384]; long size=0; int n; while((n=await s.ReadAsync(b,ct))>0){size+=n;if(size>16*1024*1024)throw new Exception("音频超过 16 MB");await f.WriteAsync(b.AsMemory(0,n),ct);}}
  ValidateWave(file);
 }
 public sealed record Target(IntPtr Hwnd,uint Pid,string Chat,bool Background);
 [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
 [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
 [DllImport("user32.dll",EntryPoint="PostMessageW",SetLastError=true)]
 static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr key,IntPtr flags);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
 [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
 [DllImport("user32.dll")] static extern uint SendInput(uint n,INPUT[] input,int size);
 [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h,uint m,IntPtr w,IntPtr l,uint flags,uint timeout,out IntPtr result);
 [StructLayout(LayoutKind.Sequential)] struct INPUT {public uint type;public UNION data;}
 [StructLayout(LayoutKind.Explicit)] struct UNION {[FieldOffset(0)]public KEY key;[FieldOffset(0)]public MOUSE mouse;}
 [StructLayout(LayoutKind.Sequential)] struct KEY {public ushort vk,scan;public uint flags,time;public UIntPtr extra;}
 [StructLayout(LayoutKind.Sequential)] struct MOUSE {public int x,y;public uint data,flags,time;public UIntPtr extra;}
 static void Key(ushort k,bool up){var a=new[]{new INPUT{type=1,data=new UNION{key=new KEY{vk=k,flags=(up?2u:0u)|(k==0xA5?1u:0u)}}}};if(SendInput(1,a,Marshal.SizeOf<INPUT>())!=1)throw new Exception("录音按键操作失败，请检查程序权限");}
 static uint WeChatProcess(IntPtr hwnd)
 {
  GetWindowThreadProcessId(hwnd,out var pid);
  if(pid==0)throw new Exception("微信窗口已关闭");
  using var process=Process.GetProcessById((int)pid);
  if(!process.ProcessName.Equals("Weixin",StringComparison.OrdinalIgnoreCase) &&
     !process.ProcessName.Equals("WeChat",StringComparison.OrdinalIgnoreCase))
   throw new Exception("目标不是微信窗口");
  return pid;
 }
 public static string CleanChatName(string name)=>System.Text.RegularExpressions.Regex.Replace((name??"").Trim(),@"(?:(?:长按|按住)鼠标\s*)?语音输入(?:文字)?$","").Trim();
 static string Chat(IntPtr h){var input=AutomationElement.FromHandle(h).FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.AutomationIdProperty,"chat_input_field"));if(input==null||string.IsNullOrWhiteSpace(input.Current.Name))throw new Exception("无法确认当前微信会话");return CleanChatName(input.Current.Name);}
 public static Target Capture(IntPtr hwnd,string chat,RecordingShortcut shortcut)
 {
  var pid=WeChatProcess(hwnd);
  var target=new Target(hwnd,pid,chat,GetForegroundWindow()!=hwnd);
  Check(target);
  var buttons=AutomationElement.FromHandle(hwnd).FindAll(TreeScope.Descendants,
      new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button));
  if(!buttons.Cast<AutomationElement>().Any(b=>b.Current.IsEnabled && shortcut.MatchesButton(b.Current.Name)))
   throw new Exception("微信发语音按钮不可用或快捷键与配置不一致");
  return target;
 }
 static void Check(Target t)
 {
  GetWindowThreadProcessId(t.Hwnd,out var pid);
  if(pid!=t.Pid || !IsWindowVisible(t.Hwnd) || IsIconic(t.Hwnd) ||
     (!t.Background && GetForegroundWindow()!=t.Hwnd) || Chat(t.Hwnd)!=t.Chat)
   throw new Exception("微信窗口或会话已变化，取消本次录音");
 }
 [StructLayout(LayoutKind.Sequential)] struct Point { public int X,Y; }
 [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left,Top,Right,Bottom; }
 [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd,ref Point pt);
 [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd,out Rect rect);
 [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

 // Use the actual voice button, never global mouse input or a saved screen position.
 enum VoiceAction { Start, Send, Cancel }
 static IntPtr VoicePoint(Target t,RecordingShortcut shortcut,VoiceAction action)
 {
  var previous=SetThreadDpiAwarenessContext((IntPtr)(-4));
  if(previous==IntPtr.Zero)throw new Exception("无法确认微信窗口缩放比例");
  try
  {
   var root=AutomationElement.FromHandle(t.Hwnd);
   var toolbar=root.FindFirst(TreeScope.Descendants,new PropertyCondition(
       AutomationElement.AutomationIdProperty,"tool_bar_accessible.chatinput_toolbar_right_view"));
   if(toolbar==null)throw new Exception("找不到微信录音工具栏");
   var buttons=toolbar.FindAll(TreeScope.Descendants,new PropertyCondition(
       AutomationElement.ControlTypeProperty,ControlType.Button));
   var controls=buttons.Cast<AutomationElement>().Where(b=>b.Current.ProcessId==t.Pid).ToArray();
   if(action!=VoiceAction.Start)
   {
    var wave=toolbar.FindFirst(TreeScope.Descendants,new PropertyCondition(
        AutomationElement.AutomationIdProperty,"wave_container"));
    if(wave==null || !controls.Any(b=>b.Current.Name=="取消"))
     throw new InvalidOperationException("未检测到微信录音面板");
   }
   var button=controls.Single(b=>b.Current.IsEnabled && (action switch {
    VoiceAction.Start => shortcut.MatchesButton(b.Current.Name),
    VoiceAction.Send => b.Current.Name=="发送语音",
    VoiceAction.Cancel => b.Current.Name=="取消",
    _ => false
   }));
   var bounds=button.Current.BoundingRectangle;
   if(bounds.IsEmpty || bounds.Width<4 || bounds.Height<4 || bounds.Width>240 || bounds.Height>240)
    throw new Exception("微信录音按钮位置无效");
   var pt=new Point{X=(int)(bounds.X+bounds.Width/2),Y=(int)(bounds.Y+bounds.Height/2)};
   if(!ScreenToClient(t.Hwnd,ref pt) || !GetClientRect(t.Hwnd,out var area) ||
      pt.X<0 || pt.Y<0 || pt.X>=area.Right || pt.Y>=area.Bottom || pt.X>32767 || pt.Y>32767)
    throw new Exception("录音按钮不在微信窗口内");
   return (IntPtr)((pt.Y<<16)|pt.X);
  }
  finally { SetThreadDpiAwarenessContext(previous); }
 }
 static void WindowMouse(Target t,uint message,IntPtr point)
 {
  GetWindowThreadProcessId(t.Hwnd,out var pid);
  if(pid!=t.Pid || !PostMessage(t.Hwnd,message,message==0x201?(IntPtr)1:IntPtr.Zero,point))
   throw new Exception("微信录音按钮操作失败");
 }
 // Unlike the hold-to-talk hotkey, clicking opens a recording panel.
 // Only the panel's dedicated Send Voice button commits a message.
 static async Task ClickVoice(Target t,RecordingShortcut shortcut,VoiceAction action,CancellationToken ct)
 {
  var point=VoicePoint(t,shortcut,action);
  WindowMouse(t,0x200,point);
  await Task.Delay(80,ct);
  if(action!=VoiceAction.Cancel)Check(t);
  if(VoicePoint(t,shortcut,action)!=point)throw new Exception("录音按钮已移动");
  ct.ThrowIfCancellationRequested();
  WindowMouse(t,0x201,point);
  try { await Task.Delay(45); }
  finally { WindowMouse(t,0x202,point); }
 }
 // For the standard VB-CABLE pair, verify that WeChat actually opened the
 // recording endpoint. A saved per-app preference alone is not proof.
 static bool CableRecording(MMDevice capture, uint pid)
 {
  var sessions=capture.AudioSessionManager.Sessions;
  for(int i=0;i<sessions.Count;i++)
  {
   using var session=sessions[i];
   if(session.State!=NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)continue;
   if(session.GetProcessID==pid)return true;
   try
   {
    using var owner=Process.GetProcessById((int)session.GetProcessID);
    using var wechat=Process.GetProcessById((int)pid);
    if(owner.MainModule?.FileName is string path &&
       string.Equals(path,wechat.MainModule?.FileName,StringComparison.OrdinalIgnoreCase))return true;
   }
   catch(ArgumentException) { }
   catch(System.ComponentModel.Win32Exception) { }
  }
  return false;
 }
 public static async Task Play(string file,string deviceId,Target target,CancellationToken ct,string recordingHotkey="Ctrl+Alt"){
  var shortcut=RecordingShortcut.Parse(recordingHotkey);var held=new List<ushort>();
  ValidateWave(file);using var e=new MMDeviceEnumerator();using var d=e.GetDevice(deviceId);if(d.State!=DeviceState.Active||d.DataFlow!=DataFlow.Render)throw new Exception("所选声卡不可用");
  bool cable=target!=null && d.FriendlyName=="CABLE Input (VB-Audio Virtual Cable)";
  if(target?.Background==true && !cable)throw new Exception("后台录音需要可核验的 VB-CABLE");
  using var capture=cable ? e.EnumerateAudioEndPoints(DataFlow.Capture,DeviceState.Active)
      .SingleOrDefault(x=>x.FriendlyName=="CABLE Output (VB-Audio Virtual Cable)") : null;
  if(cable && (capture==null || capture.AudioEndpointVolume.Mute || d.AudioEndpointVolume.Mute))
   throw new Exception("VB-CABLE 录音端不可用或已静音");
  uint pid=0;
  if(cable)
  {
   GetWindowThreadProcessId(target.Hwnd,out pid);
   if(pid==0 || CableRecording(capture,pid))throw new Exception("无法确认微信录音空闲");
  }
  using var reader=new AudioFileReader(file);using var output=new WasapiOut(d,AudioClientShareMode.Shared,true,100);output.Init(reader);Exception error=null;output.PlaybackStopped+=(_,a)=>error=a.Exception;
  bool holding=false,done=false;
  try{
   if(target!=null)
   {
    var until=DateTime.UtcNow.AddSeconds(5);
    while(shortcut.Keys.Any(k=>(GetAsyncKeyState(k)&0x8000)!=0))
    {ct.ThrowIfCancellationRequested();if(DateTime.UtcNow>until)throw new Exception("请松开录音快捷键");await Task.Delay(30,ct);}
    Check(target);ct.ThrowIfCancellationRequested();
    if(target.Background)
    {
     await ClickVoice(target,shortcut,VoiceAction.Start,ct);
     holding=true;
    }
    else
    {
     holding=true;
     foreach(var k in shortcut.Keys){ct.ThrowIfCancellationRequested();held.Add(k);Key(k,false);}
    }
    await Task.Delay(500,ct);
    if(cable)
    {
     // Re-enumerate sessions after key-down, since the session list is a snapshot.
     for(int attempt=0;;attempt++)
     {
      using var active=e.GetDevice(capture.ID);
      if(CableRecording(active,pid))break;
      if(attempt>=9)throw new Exception("微信未在 VB-CABLE 上开始录音，已取消");
      await Task.Delay(80,ct);
     }
     Check(target);
     if(target.Background)VoicePoint(target,shortcut,VoiceAction.Cancel);
    }
   }
   var end=DateTime.UtcNow.AddSeconds(reader.TotalTime.TotalSeconds+10);
   float peak=0;
   output.Play();
   while(output.PlaybackState==PlaybackState.Playing)
   {
    ct.ThrowIfCancellationRequested();
    if(DateTime.UtcNow>end)throw new Exception("音频设备播放超时");
    if(target!=null)Check(target);
    if(cable)peak=Math.Max(peak,capture.AudioMeterInformation.MasterPeakValue);
    await Task.Delay(80,ct);
   }
   if(error!=null)throw new Exception("播放失败",error);
   if(cable && peak<=0)throw new Exception("虚拟录音端未检测到音频信号");
   await Task.Delay(350,ct);
   if(target!=null)Check(target);
   if(target?.Background==true)
   {
    using var active=e.GetDevice(capture.ID);
    if(!CableRecording(active,pid))throw new Exception("微信录音已中断");
    await ClickVoice(target,shortcut,VoiceAction.Send,ct);
   }
   done=true;
  }finally
  {
   try{output.Stop();}
   finally
   {
    if(holding)
    {
     if(!done && target.Background)
     {
      // Never press Escape on a background window: it can hide the whole chat.
      await Task.Delay(200);
      try { await ClickVoice(target,shortcut,VoiceAction.Cancel,CancellationToken.None); }
      catch(InvalidOperationException) { } // No recording panel to cancel.
     }
     if(!done && !target.Background)SendMessageTimeout(target.Hwnd,0x100,(IntPtr)0x1B,IntPtr.Zero,2,300,out _);
     Exception releaseError=null;
     foreach(var k in held.AsEnumerable().Reverse()){try{Key(k,true);}catch(Exception ex){releaseError??=ex;}}
     if(releaseError!=null)throw releaseError;
    }
   }
  }
 }
}
