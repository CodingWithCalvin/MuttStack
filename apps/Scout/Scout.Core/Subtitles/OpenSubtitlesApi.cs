using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Scout.Core.Subtitles;

internal enum OpenSubtitlesOperation { Login, Search, RequestDownloadLink, FetchCaptionFile }

internal sealed class OpenSubtitlesAccessException(OpenSubtitlesOperation operation,string message,HttpStatusCode? status=null,DateTimeOffset? retryAfter=null):IOException(message) {
 public OpenSubtitlesOperation Operation {get;}=operation;
 public HttpStatusCode? Status {get;}=status;
 public bool Transient=>Status is null or HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
 public DateTimeOffset? RetryAfter {get;}=retryAfter;
}
internal sealed class OpenSubtitlesApi:IDisposable {
 readonly OpenSubtitlesCredentials credentials;readonly HttpClient http;string host="api.opensubtitles.com",token="";bool loggedIn;
 static readonly SemaphoreSlim RateGate=new(1,1);static DateTimeOffset nextRequest=DateTimeOffset.MinValue,nextLogin=DateTimeOffset.MinValue;
 public int? Remaining {get;private set;}
 public DateTimeOffset? ResetAt {get;private set;}
 readonly IProgress<string>? progress;readonly Func<TimeSpan,CancellationToken,Task> wait;
 public bool Ready=>loggedIn;
 public OpenSubtitlesApi(OpenSubtitlesCredentials credentials,HttpMessageHandler? handler=null,IProgress<string>? progress=null,Func<TimeSpan,CancellationToken,Task>? wait=null) {
  this.progress=progress;this.wait=wait??((delay,ct)=>Task.Delay(delay,ct));
  credentials.Validate();this.credentials=credentials;
  http=new(handler??new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All}){Timeout=TimeSpan.FromSeconds(45)};
 }
 async Task Login(CancellationToken ct) {
  if(loggedIn)return;
  if(credentials.Username.Length==0){loggedIn=true;return;}
  var result=await Json(OpenSubtitlesOperation.Login,HttpMethod.Post,"login",new JsonObject{["username"]=credentials.Username,["password"]=credentials.Password},ct);
  var selected=result.Text("base_url","api.opensubtitles.com");
  if(selected is not ("api.opensubtitles.com" or "vip-api.opensubtitles.com"))throw new InvalidDataException("OpenSubtitles login (POST) returned an untrusted API host.");
  var value=result.Text("token");if(string.IsNullOrWhiteSpace(value)||value.Length>8192||value.Any(char.IsWhiteSpace)||value.Any(char.IsControl))throw new InvalidDataException("OpenSubtitles login (POST) returned no usable token.");
  host=selected;token=value;loggedIn=true;
 }
 public async Task<JsonObject> Search(string parentParameter,string parentId,int season,int page,CancellationToken ct) {
  await Login(ct);
  if(parentParameter is not ("parent_tmdb_id" or "parent_imdb_id")||!System.Text.RegularExpressions.Regex.IsMatch(parentId,"^[1-9][0-9]*$")||season<0||page<1)throw new ArgumentException("Invalid subtitle search identity.");
  var query=new SortedDictionary<string,string>(StringComparer.Ordinal){["ai_translated"]="exclude",["foreign_parts_only"]="exclude",["languages"]="en",[parentParameter]=parentId,["season_number"]=season.ToString(System.Globalization.CultureInfo.InvariantCulture),["type"]="episode"};
  if(page>1)query["page"]=page.ToString(System.Globalization.CultureInfo.InvariantCulture);
  return await Json(OpenSubtitlesOperation.Search,HttpMethod.Get,"subtitles?"+string.Join("&",query.Select(p=>p.Key+"="+p.Value)),null,ct);
 }
 public async Task<byte[]> Download(long fileId,CancellationToken ct) {
  await Login(ct);if(fileId<=0)throw new ArgumentException("Invalid OpenSubtitles file ID.");
  if(Remaining==0)throw new OpenSubtitlesAccessException(OpenSubtitlesOperation.RequestDownloadLink,"OpenSubtitles download quota reached.",HttpStatusCode.NotAcceptable,ResetAt);
  // This POST spends one download allowance. Never retry it automatically.
  var ticket=await Json(OpenSubtitlesOperation.RequestDownloadLink,HttpMethod.Post,"download",new JsonObject{["file_id"]=fileId,["sub_format"]="srt"},ct);
  if(ticket["remaining"] is JsonValue remaining&&remaining.TryGetValue<double>(out var n)&&double.IsFinite(n)&&n>=0)Remaining=(int)Math.Min(n,int.MaxValue);
  ResetAt=Reset(ticket.Text("reset_time_utc"));
  if(!Uri.TryCreate(ticket.Text("link"),UriKind.Absolute,out var uri))throw new InvalidDataException("OpenSubtitles request download link (POST) returned an invalid subtitle address.");
  return await Send(OpenSubtitlesOperation.FetchCaptionFile,HttpMethod.Get,uri,null,12*1024*1024,ct);
 }
 static DateTimeOffset? Reset(string text)=>DateTimeOffset.TryParse(text,out var date)&&date>DateTimeOffset.UtcNow&&date<DateTimeOffset.UtcNow.AddDays(2)?date:null;
 async Task<JsonObject> Json(OpenSubtitlesOperation operation,HttpMethod method,string path,JsonObject? body,CancellationToken ct) {
  var bytes=await Send(operation,method,new Uri($"https://{host}/api/v1/"+path),body,4*1024*1024,ct);
  try{return JsonNode.Parse(Encoding.UTF8.GetString(bytes))?.AsObject()??throw new InvalidDataException($"OpenSubtitles {Label(operation)} returned an empty response.");}
  catch(Exception ex) when(ex is System.Text.Json.JsonException or InvalidOperationException){throw new InvalidDataException($"OpenSubtitles {Label(operation)} returned invalid JSON.");}
 }
 static string Label(OpenSubtitlesOperation operation)=>operation switch {
  OpenSubtitlesOperation.Login=>"login (POST)", OpenSubtitlesOperation.Search=>"search (GET)",
  OpenSubtitlesOperation.RequestDownloadLink=>"request download link (POST)", OpenSubtitlesOperation.FetchCaptionFile=>"fetch caption file (GET)",
  _=>throw new ArgumentOutOfRangeException(nameof(operation))
 };
 static void Validate(Uri uri,OpenSubtitlesOperation operation) {
  bool api=operation!=OpenSubtitlesOperation.FetchCaptionFile;
  bool trusted=api?uri.Host is "api.opensubtitles.com" or "vip-api.opensubtitles.com":
   uri.Host is "opensubtitles.com" or "www.opensubtitles.com" or "dl.opensubtitles.com" or "dl.opensubtitles.org" or "dl.osdb.link";
  string? expectedPath=operation switch {
   OpenSubtitlesOperation.Login=>"/api/v1/login", OpenSubtitlesOperation.Search=>"/api/v1/subtitles",
   OpenSubtitlesOperation.RequestDownloadLink=>"/api/v1/download", _=>null
  };
  if(!trusted||uri.Scheme!="https"||!uri.IsDefaultPort||uri.UserInfo!=""||uri.Fragment!=""||
   expectedPath!=null&&uri.AbsolutePath!=expectedPath)
   throw new InvalidDataException($"OpenSubtitles {Label(operation)} returned an untrusted address.");
 }
 async Task<byte[]> Send(OpenSubtitlesOperation operation,HttpMethod method,Uri uri,JsonObject? body,int maximum,CancellationToken ct) {
  for(int attempt=0;;attempt++) {
   ct.ThrowIfCancellationRequested();
   try{return await SendOnce(operation,method,uri,body,maximum,ct);}
   catch(OpenSubtitlesAccessException ex) when(method==HttpMethod.Get&&ex.Transient&&attempt<2) {
    var delay=ex.RetryAfter is {} retry?retry-DateTimeOffset.UtcNow:TimeSpan.FromSeconds(1<<attempt);
    // Do not retry before a long server-requested pause, or retry quota/auth failures.
    if(delay>TimeSpan.FromSeconds(10))throw;
    if(delay<TimeSpan.Zero)delay=TimeSpan.Zero;
    progress?.Report($"{ex.Message} Retrying read request ({attempt+2}/3)…");
    await wait(delay,ct);
   }
  }
 }
 async Task<byte[]> SendOnce(OpenSubtitlesOperation operation,HttpMethod method,Uri uri,JsonObject? body,int maximum,CancellationToken ct) {
  bool api=operation!=OpenSubtitlesOperation.FetchCaptionFile;
  string trustedHost=host;
  try {
   var initialUri=uri;
   for(int redirect=0;;redirect++) {
    Validate(uri,operation);
    trustedHost=uri.Host;
    if(api) {
     await RateGate.WaitAsync(ct);
     try {var next=uri.AbsolutePath.EndsWith("/login",StringComparison.Ordinal)&&nextLogin>nextRequest?nextLogin:nextRequest;var delay=next-DateTimeOffset.UtcNow;
      if(delay>TimeSpan.Zero)await Task.Delay(delay,ct);nextRequest=DateTimeOffset.UtcNow.AddMilliseconds(250);
      if(uri.AbsolutePath.EndsWith("/login",StringComparison.Ordinal))nextLogin=DateTimeOffset.UtcNow.AddSeconds(1);
     }finally{RateGate.Release();}
    }
    using var request=new HttpRequestMessage(method,uri);request.Headers.UserAgent.ParseAdd("Scout v0.9.12");
    // Temporary download links are bearer capabilities, never durable provenance.
    // No API key, user token or password is forwarded to the file host.
    if(api){request.Headers.Add("Api-Key",credentials.ApiKey);if(token.Length>0)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);}
    if(body!=null)request.Content=new StringContent(body.ToJsonString(),Encoding.UTF8,"application/json");
    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(http.Timeout);
    using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
    if((int)response.StatusCode is >=300 and <400) {
     if(method!=HttpMethod.Get||response.Headers.Location==null||redirect==2)
      throw Failure(operation,uri,initialUri,"Unexpected or excessive redirect.",response);
     if(!Uri.TryCreate(uri,response.Headers.Location,out var redirected))
      throw Failure(operation,uri,initialUri,"Invalid redirect.",response);
     uri=redirected;continue;
    }
    if(!response.IsSuccessStatusCode) {
     throw Failure(operation,uri,initialUri,response.StatusCode switch {
      HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when api=>"OpenSubtitles credentials were rejected; check the API key and account login.",
      HttpStatusCode.NotAcceptable when api=>"OpenSubtitles download quota reached.",
      HttpStatusCode.TooManyRequests=>"OpenSubtitles request limit reached.",
      _=>""},response);
    }
    if(response.Content.Headers.ContentLength>maximum)throw new InvalidDataException($"OpenSubtitles {Label(operation)} response exceeds the size limit.");
    await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);using var output=new MemoryStream();var buffer=new byte[16384];int count;
    while((count=await input.ReadAsync(buffer,deadline.Token))>0){if(output.Length+count>maximum)throw new InvalidDataException($"OpenSubtitles {Label(operation)} response exceeds the size limit.");output.Write(buffer,0,count);}
    return output.ToArray();
   }
  }catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw TransportFailure(operation,trustedHost,"Request timed out.");}
  catch(HttpRequestException){throw TransportFailure(operation,trustedHost,"Connection failed.");}
  catch(IOException ex) when(ex is not OpenSubtitlesAccessException){throw TransportFailure(operation,trustedHost,"Connection interrupted.");}
 }

 static string Utc(DateTimeOffset value)=>value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'",CultureInfo.InvariantCulture);

 static OpenSubtitlesAccessException TransportFailure(OpenSubtitlesOperation operation,string trustedHost,string reason)=>
  new(operation,$"OpenSubtitles {Label(operation)} on {trustedHost} at {Utc(DateTimeOffset.UtcNow)}. {reason}");

 OpenSubtitlesAccessException Failure(OpenSubtitlesOperation operation,Uri uri,Uri initialUri,string reason,HttpResponseMessage response) {
  var now=DateTimeOffset.UtcNow;
  var retry=response.Headers.RetryAfter?.Date;
  if(retry==null&&response.Headers.RetryAfter?.Delta is {} delay)
   retry=delay<DateTimeOffset.MaxValue-now?now+delay:DateTimeOffset.MaxValue;
  var details=new List<string> {$"OpenSubtitles {Label(operation)} on {uri.Host} returned HTTP {(int)response.StatusCode} at {Utc(now)}."};
  if(reason.Length!=0)details.Add(reason);
  AddId("CF-Ray", @"\A[0-9A-Fa-f]{16,32}(?:-[A-Za-z]{3})?\z");
  AddId("X-Request-ID", @"\A[A-Za-z0-9][A-Za-z0-9-]{0,95}\z");
  if(retry.HasValue)details.Add("Retry-After: "+Utc(retry.Value)+".");
  return new(operation,string.Join(" ",details),response.StatusCode,retry);

  // Provider headers are remote input. Only these two bounded identifiers can
  // enter reports. Skip echoes of authentication or signed download addresses.
  void AddId(string header,string pattern) {
   if(!response.Headers.NonValidated.TryGetValues(header,out var values)||values.Count!=1)return;
   var value=values.First();
   if(value.Length is 0 or >96||!Regex.IsMatch(value,pattern,RegexOptions.CultureInvariant))return;
   if(new[]{credentials.ApiKey,credentials.Username,credentials.Password,token}.Any(s=>s.Length>0&&value.Contains(s,StringComparison.OrdinalIgnoreCase)))return;
   if(operation==OpenSubtitlesOperation.FetchCaptionFile&&(EchoesTicket(uri,value)||EchoesTicket(initialUri,value)))return;
   details.Add(header+": "+value+".");
  }
  static bool EchoesTicket(Uri address,string id) {
   var path=address.GetComponents(UriComponents.PathAndQuery,UriFormat.Unescaped);
   return path.Contains(id,StringComparison.OrdinalIgnoreCase)||path.Split(['/','?','&','='],StringSplitOptions.RemoveEmptyEntries)
    .Any(segment=>segment.Length>=6&&id.Contains(segment,StringComparison.OrdinalIgnoreCase));
  }
 }
 public void Dispose()=>http.Dispose();
}
