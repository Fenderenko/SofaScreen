// Page for the browser of a TV, and opening of that page on LG and Samsung TVs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

static class WebPage
{
    // The script is limited to ES5: browsers of TVs made before about 2018 know nothing newer.
    const string Html = @"<!DOCTYPE html><html lang=""uk""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width""><title>Екран комп'ютера</title><style>
html,body{margin:0;height:100%;background:#0b0f14;color:#fff;font-family:Arial,Helvetica,sans-serif;overflow:hidden}
video{position:absolute;left:0;top:0;width:100%;height:100%;background:#000;display:none}
#box{position:absolute;left:8%;right:8%;top:32%;text-align:center}#t{font-size:46px;margin:0 0 22px}#d{font-size:28px;line-height:1.45;color:#b4c0cc}
#m{position:absolute;left:0;right:0;bottom:7%;text-align:center;display:none}#m span{background:#1c64c8;border-radius:8px;padding:16px 30px;font-size:28px}
</style></head><body><video id=""v"" playsinline></video><div id=""box""><p id=""t"">З'єднуюся…</p><p id=""d""></p></div><div id=""m""><span>Натисніть OK на пульті, щоб увімкнути звук</span></div><script>
(function(){
var v=document.getElementById('v'),box=document.getElementById('box'),t=document.getElementById('t'),d=document.getElementById('d'),m=document.getElementById('m');
var MS=window.MediaSource||window.WebKitMediaSource,target=1,current='',ws=null,timer=null,fails=0,stops=0,frames={d:0,n:0};
function count(){var q=v.getVideoPlaybackQuality?v.getVideoPlaybackQuality():null;return {d:q?q.droppedVideoFrames:v.webkitDroppedFrameCount||0,n:q?q.totalVideoFrames:v.webkitDecodedFrameCount||0}}
function can(){var c=false;try{c=!!(MS&&window.WebSocket&&MS.isTypeSupported('video/mp4; codecs=""avc1.64002a,mp4a.40.2""'))}catch(e){}
 var h='';try{h=v.canPlayType('application/vnd.apple.mpegurl')||v.canPlayType('application/x-mpegURL')}catch(e){}return (c?'1':'0')+'&hls='+(h?'1':'0')}
function show(a,b){t.innerHTML=a;d.innerHTML=b;box.style.display='block';v.style.display='none'}
function shown(){box.style.display='none';v.style.display='block'}
function start(){var p;v.muted=false;try{p=v.play()}catch(e){}
 if(p&&p['catch'])p['catch'](function(){v.muted=true;m.style.display='block';var q=v.play();if(q&&q['catch'])q['catch'](function(){})})}
function ok(){if(v.muted||v.paused){v.muted=false;m.style.display='none';v.play()}var r=document.documentElement,f=r.requestFullscreen||r.webkitRequestFullscreen;if(f&&!document.fullscreenElement&&!document.webkitFullscreenElement)try{var p=f.call(r);if(p&&p['catch'])p['catch'](function(){})}catch(e){}}
document.onkeydown=function(e){if(e.keyCode===13||e.keyCode===32)ok()};document.onclick=ok;
function close(){if(ws){var w=ws;ws=null;w.onclose=null;w.close()}if(timer){clearInterval(timer);timer=null}current='';m.style.display='none'}
function mse(s){var ms=new MS(),q=[],sb=null;v.src=(window.URL||window.webkitURL).createObjectURL(ms);
 ms.addEventListener('sourceopen',function(){if(sb)return;sb=ms.addSourceBuffer('video/mp4; codecs=""'+s.codec+',mp4a.40.2""');
  function pump(){if(sb.updating||!q.length)return;try{sb.appendBuffer(q.shift())}catch(e){if(e.name==='QuotaExceededError'&&v.buffered.length){try{sb.remove(0,Math.max(0.1,v.currentTime-1))}catch(x){}}else restart()}}
  sb.addEventListener('updateend',function(){pump();if(!q.length&&!sb.updating&&v.buffered.length&&v.currentTime-v.buffered.start(0)>12)try{sb.remove(0,v.currentTime-4)}catch(e){}});
  ws=new WebSocket('ws://'+location.host+s.url);ws.binaryType='arraybuffer';ws.onmessage=function(e){q.push(new Uint8Array(e.data));pump()};ws.onclose=restart;start()},false);
 timer=setInterval(function(){var b=v.buffered,n=b.length;if(!n)return;var end=b.end(n-1),lag=end-v.currentTime;
  if(v.currentTime<b.start(n-1)-0.05||lag>target+1.5){stops++;v.currentTime=Math.max(b.start(n-1),end-target);return}
  v.playbackRate=lag>target+0.25?1.05:lag<Math.max(target*0.4,target-0.3)?0.95:1;if(v.paused&&!document.hidden)start()},500)}
function restart(){close();show('Зв\'язок перервано','Підключаюся знову…')}
v.onplaying=shown;v.onwaiting=function(){if(current)stops++};v.onerror=function(){if(current&&++fails>2)bad=1;restart()};var bad=0;
function ask(){var x=new XMLHttpRequest();x.open('GET','/state?mse='+(bad?'0':can().charAt(0))+'&hls='+can().slice(-1)+'&stops='+stops+'&drop='+count().d+'&shown='+count().n+'&r='+new Date().getTime(),true);x.timeout=5000;
 x.onload=function(){var s;try{s=JSON.parse(x.responseText)}catch(e){return}target=s.target||1;
  if(s.state==='ask'){close();show('Підтвердьте на комп\'ютері','Програма на комп\'ютері питає, чи показати екран на цьому пристрої. Натисніть там «Дозволити».')}
  else if(s.state==='denied'){close();show('Перегляд не дозволено','На комп\'ютері натиснули «Відмовити». Щоб спитати знову, перезапустіть там показ через браузер.')}
  else if(s.state==='no'){close();show('Цей браузер не показує відео наживо','Спробуйте інший спосіб підключення у програмі на комп\'ютері.')}
  else if(s.state==='wait'){close();show('Готую зображення…','Це займе кілька секунд.')}
  else if(s.state==='play'&&s.url!==current){close();current=s.url;if(s.kind==='mse')mse(s);else{v.src=s.url;start()}}};
 x.onerror=function(){if(!current)show('Комп\'ютер не відповідає','Перевірте, чи працює програма на комп\'ютері.')};x.send()}
if(!window.XMLHttpRequest||!window.JSON){show('Браузер застарий','Спробуйте інший спосіб підключення.')}else{ask();setInterval(ask,1500)}
})();</script></body></html>";

    public static byte[] Bytes { get { return Encoding.UTF8.GetBytes(Html); } }
}

// Opens the page in the TV's own browser. The TV asks its user for permission once and then hands out a key.
static class RemoteOpen
{
    static RemoteOpen()
    {
        // The control ports of TVs use self-signed certificates. Other connections keep the normal check.
        ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            var r = sender as HttpWebRequest; IPAddress ip;
            return r != null && (r.RequestUri.Port == 3001 || r.RequestUri.Port == 8002) && IPAddress.TryParse(r.RequestUri.Host, out ip) && IsPrivate(ip);
        };
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
    }

    static bool IsPrivate(IPAddress a) { byte[] b = a.GetAddressBytes(); return b.Length == 4 && (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] < 32)); }

    public static bool Supported(TvProfile tv) { return tv.Address.Length > 0 && (tv.Brand == "lg" || tv.Brand == "samsung"); }

    public static bool Try(TvProfile tv, string url, WaitHandle stop)
    {
        try { return tv.Brand == "lg" ? Lg(tv, url, stop) : Samsung(tv, url, stop); }
        catch (Exception e) { Log.Write("open on tv: {0}", (e.InnerException ?? e).Message); return false; }
    }

    static ClientWebSocket Connect(string address)
    {
        var w = new ClientWebSocket();
        using (var limit = new CancellationTokenSource(5000)) w.ConnectAsync(new Uri(address), limit.Token).GetAwaiter().GetResult();
        return w;
    }

    static void Send(ClientWebSocket w, object message)
    {
        var b = new ArraySegment<byte>(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(message)));
        using (var limit = new CancellationTokenSource(5000)) w.SendAsync(b, WebSocketMessageType.Text, true, limit.Token).GetAwaiter().GetResult();
    }

    static Dictionary<string, object> Receive(ClientWebSocket w, CancellationToken limit)
    {
        var b = new byte[65536]; int at = 0; WebSocketReceiveResult r;
        do { r = w.ReceiveAsync(new ArraySegment<byte>(b, at, b.Length - at), limit).GetAwaiter().GetResult(); at += r.Count; } while (!r.EndOfMessage && at < b.Length);
        return r.MessageType == WebSocketMessageType.Close ? null : new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(b, 0, at));
    }

    static object Map(params object[] flat) { var d = new Dictionary<string, object>(); for (int i = 0; i < flat.Length; i += 2) d[(string)flat[i]] = flat[i + 1]; return d; }
    static string Text(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : ""; }
    static Dictionary<string, object> Child(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null; }

    static bool Lg(TvProfile tv, string url, WaitHandle stop)
    {
        ClientWebSocket w;
        try { w = Connect("ws://" + tv.Address + ":3000"); } catch { w = Connect("wss://" + tv.Address + ":3001"); }
        using (w) using (var limit = new CancellationTokenSource(45000))
        {
            var payload = (Dictionary<string, object>)Map("forcePairing", false, "pairingType", "PROMPT", "manifest", Map("manifestVersion", 1, "permissions", new[] { "LAUNCH", "LAUNCH_WEBAPP", "CONTROL_DISPLAY", "READ_INSTALLED_APPS" }));
            if (tv.PairingKey.Length > 0) payload["client-key"] = tv.PairingKey;
            Send(w, Map("type", "register", "id", "register_0", "payload", payload));
            while (!stop.WaitOne(0))
            {
                var m = Receive(w, limit.Token); if (m == null) return false;
                if (Text(m, "type") == "error") { Log.Write("lg: {0}", Text(m, "error")); return false; }
                if (Text(m, "type") != "registered") continue;
                string key = Text(Child(m, "payload"), "client-key"); if (key.Length > 0 && key != tv.PairingKey) { tv.PairingKey = key; Settings.Save(); }
                Send(w, Map("type", "request", "id", "open_1", "uri", "ssap://system.launcher/open", "payload", Map("target", url)));
                m = Receive(w, limit.Token);
                return Text(m, "type") == "response";
            }
            return false;
        }
    }

    static bool Samsung(TvProfile tv, string url, WaitHandle stop)
    {
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes("SofaScreen"));
        using (var w = Connect("wss://" + tv.Address + ":8002/api/v2/channels/samsung.remote.control?name=" + Uri.EscapeDataString(name) + (tv.PairingKey.Length > 0 ? "&token=" + tv.PairingKey : "")))
        using (var limit = new CancellationTokenSource(45000))
            while (!stop.WaitOne(0))
            {
                var m = Receive(w, limit.Token); if (m == null) return false;
                string e = Text(m, "event"); if (e == "ms.channel.unauthorized" || e == "ms.channel.timeOut") return false;
                if (e != "ms.channel.connect") continue;
                string key = Text(Child(m, "data"), "token"); if (key.Length > 0 && key != tv.PairingKey) { tv.PairingKey = key; Settings.Save(); }
                Send(w, Map("method", "ms.channel.emit", "params", Map("event", "ed.apps.launch", "to", "host", "data", Map("action_type", "NATIVE_LAUNCH", "appId", "org.tizen.browser", "metaTag", url))));
                Thread.Sleep(500); return true;
            }
        return false;
    }
}
