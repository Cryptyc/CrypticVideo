using System.IO.Compression;
using System.Net;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Portable, offline review package: a self-contained HTML client, JSON
/// feedback, spreadsheet-friendly CSV and optionally a copy of a rendered
/// MP4. Browser reviewers can annotate/reply/sign off locally then download
/// a feedback JSON for reconciliation back in the project.
/// </summary>
internal static class ReviewPackageService
{
    public static async Task ExportAsync(EditorProject project,
        ReviewVersion version, string targetZip, string? renderedMp4,
        CancellationToken token)
    {
        if (!project.ActiveSequence.ReviewVersions.Any(v => v.Id == version.Id) ||
            version.Fingerprint != ReviewService.CurrentFingerprint(project))
            throw new InvalidOperationException(
                "Create a fresh review version after editing before packaging.");
        if (!targetZip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Review package must be a .zip file.");
        if (!string.IsNullOrWhiteSpace(renderedMp4))
        {
            if (!File.Exists(renderedMp4) ||
                !Path.GetExtension(renderedMp4).Equals(".mp4",
                    StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(renderedMp4).Length > 4L * 1024 * 1024 * 1024)
                throw new InvalidOperationException(
                    "Choose an existing MP4 export under 4 GiB.");
        }
        var exchange = ReviewService.CaptureExchange(project.ActiveSequence,
            version.Id);
        var json = ReviewService.Serialize(exchange);
        if (Encoding.UTF8.GetByteCount(json) > 2 * 1024 * 1024)
            throw new InvalidOperationException(
                "Review feedback is larger than the 2 MiB interchange limit. " +
                "Archive or resolve older threads before exporting a new package.");
        // Freeze all review metadata before waiting for admission. The
        // active sequence may change while the package is queued.
        var html = Html(project.ActiveSequence.Name, version, json, renderedMp4 is not null);
        var commentsCsv = Csv(project.ActiveSequence.ReviewComments);
        var packageDirectory = Path.GetDirectoryName(Path.GetFullPath(targetZip))!;
        Directory.CreateDirectory(packageDirectory);
        var temporary = Path.Combine(packageDirectory,
            "." + Guid.NewGuid().ToString("N") + ".review-tmp");
        try
        {
            using var admission = await GlobalResourceManager.Shared.AcquireAsync(
                GlobalResourceManager.Priority.Normal, 1, 2, token, "Review package archive");
            token = admission.Token;
            await using (var output = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create,
                leaveOpen: true))
            {
                await AddText(zip, "review.html", html, token);
                await AddText(zip, "review-feedback.json", json, token);
                await AddText(zip, "comments.csv", commentsCsv, token);
                if (renderedMp4 is not null)
                {
                    var entry = zip.CreateEntry("review.mp4",
                        CompressionLevel.NoCompression);
                    await using var source = new FileStream(renderedMp4,
                        FileMode.Open, FileAccess.Read, FileShare.Read,
                        81920, useAsync: true);
                    await using var copy = entry.Open();
                    await source.CopyToAsync(copy, 81920, token);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, targetZip, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task AddText(ZipArchive zip, string name,
        string content, CancellationToken token)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream,
            new UTF8Encoding(false), 1024, leaveOpen: true);
        await writer.WriteAsync(content.AsMemory(), token);
    }

    private static string Csv(IReadOnlyList<ReviewComment> notes)
    {
        static string Cell(string value)
        {
            // Spreadsheet cells beginning with formula operators must be
            // treated as text, never evaluated by CSV viewers.
            var safe = value.Replace("\r", " ").Replace("\n", " ");
            var trimmed = safe.TrimStart();
            if (trimmed.StartsWith('=') || trimmed.StartsWith('+') ||
                trimmed.StartsWith('-') || trimmed.StartsWith('@'))
                safe = "'" + safe;
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        }
        var rows = new StringBuilder(
            "ID,TimeSeconds,EndSeconds,Priority,Status,Author,Text,Replies\r\n");
        foreach (var note in notes.OrderBy(n => n.Start))
            rows.Append(Cell(note.Id)).Append(',')
                .Append(note.Start.ToString("0.###",
                    System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                .Append(note.End.ToString("0.###",
                    System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                .Append(Cell(note.Priority.ToString())).Append(',')
                .Append(Cell(note.Status.ToString())).Append(',')
                .Append(Cell(note.Author)).Append(',')
                .Append(Cell(note.Text)).Append(',')
                .Append(note.Replies?.Count ?? 0).Append("\r\n");
        return rows.ToString();
    }

    private static string Html(string sequenceName, ReviewVersion version,
        string json, bool includesVideo)
    {
        // Encode the payload into base64 rather than embedding user-authored
        // strings in <script> markup. Review text is rendered with textContent
        // so notes cannot execute HTML/JS in an offline browser.
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var title = WebUtility.HtmlEncode(sequenceName);
        var versionName = WebUtility.HtmlEncode(version.Name);
        var video = includesVideo
            ? "<video id=\"player\" controls preload=\"metadata\" src=\"review.mp4\"></video>"
            : "<p>No video included. Open this package beside the delivered video, or request an MP4-enabled review package.</p>";
        const string template = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>%SEQUENCE% — CrypticVideo Review</title>
<style>
:root{color-scheme:dark;font-family:system-ui,sans-serif;background:#101724;color:#eaf2fe}
body{max-width:1100px;margin:25px auto;padding:0 20px}
h1{font-size:1.65rem;margin-bottom:4px} .sub{color:#aec5dd}
video{display:block;width:100%;max-height:540px;background:black;border-radius:12px;margin:18px 0}
section{background:#1b2638;border:1px solid #364961;border-radius:12px;padding:15px;margin:16px 0}
label{display:inline-block;margin:5px 9px 5px 0;color:#cbdcf0}
input,textarea,select,button{font:inherit;border-radius:6px;padding:8px;margin:4px;background:#283953;border:1px solid #536b89;color:white}
input[type=number]{width:110px}textarea{width:min(96%,680px);height:68px;vertical-align:top}
button{cursor:pointer;background:#335e94}button:hover{background:#4779b4}
.entry{border-top:1px solid #44536c;padding:10px 0}
.tag{font-weight:700;color:#ffc27f}.resolved{color:#77d2aa}
.muted{color:#aec5dd;font-size:.9rem}.reply{margin-left:24px;padding:6px;border-left:3px solid #526985}
footer{color:#aac0d8;padding:25px 0;font-size:.85rem}
</style>
</head>
<body>
<h1>%SEQUENCE%</h1><div class="sub">CrypticVideo review package · %VERSION%</div>
<p>This review runs entirely offline. Add comments or replies and download the feedback file to send back to the editor. The source video and project are never modified.</p>
%VIDEO%
<section><h2>Add timecoded feedback</h2>
<label>Reviewer <input id="reviewer" placeholder="Your name" maxlength="100"></label>
<label>At (seconds) <input id="at" type="number" min="0" max="86400" step=".001" value="0"></label>
<label>End (seconds) <input id="end" type="number" min="0" max="86400" step=".001" value="0"></label>
<label>Priority <select id="priority"><option>Normal</option><option>High</option><option>Blocking</option></select></label><br>
<textarea id="message" maxlength="4000" placeholder="What should change?"></textarea><br>
<button id="add">Add comment</button><button id="fromvideo">Use video time</button></section>
<section><h2>Comments &amp; replies</h2><div id="comments"></div></section>
<section><h2>Version decision</h2>
<label>Reviewer <input id="signer" placeholder="Your name" maxlength="100"></label>
<select id="decision"><option>Approved</option><option>ChangesRequested</option></select>
<input id="decisionNote" placeholder="Optional sign-off note" maxlength="2000"><br>
<label><input type="checkbox" id="checkPicture">Picture checked</label>
<label><input type="checkbox" id="checkAudio">Audio checked</label>
<label><input type="checkbox" id="checkCaptions">Captions checked</label>
<label><input type="checkbox" id="checkFeedback">Feedback resolved</label><br>
<button id="sign">Record decision</button><div id="decisions"></div></section>
<section><h2>Return feedback</h2>
<p>Download the complete JSON with new comments, replies, status updates and approvals. In CrypticVideo, open Review &amp; Collaboration and choose Import feedback.</p>
<button id="download">Download review-feedback.json</button></section>
<footer>Offline review · comments use sequence seconds (not source-media time) · no accounts, tracking, uploads or network requests.</footer>
<script>
"use strict";
const payload=JSON.parse(new TextDecoder().decode(Uint8Array.from(atob("%DATA%"),c=>c.charCodeAt(0))));
const $=id=>document.getElementById(id);
const player=$("player");
const uid=()=>Date.now().toString(36)+Math.random().toString(36).slice(2,12);
const utc=()=>new Date().toISOString();
function el(tag,text,cls){const e=document.createElement(tag);if(text!==undefined)e.textContent=String(text);if(cls)e.className=cls;return e;}
function reviewer(){const name=$("reviewer").value.trim();if(!name||name.length>100)throw Error("Enter a reviewer name (100 characters maximum).");return name;}
function cleanTime(value){const t=Number(value);if(!Number.isFinite(t)||t<0||t>86400)throw Error("Times must be between 0 and 86400 seconds.");return t;}
function render(){
 const root=$("comments");root.replaceChildren();
 const items=payload.comments.slice().sort((a,b)=>a.start-b.start);
 for(const note of items){
  const section=el("div",undefined,"entry");
  const jump=el("button",note.start.toFixed(3)+"s");jump.onclick=()=>{if(player){player.currentTime=note.start;player.play().catch(()=>{});}};section.append(jump);
  section.append(el("span"," "+note.priority+" · "+note.status+" · "+note.author,
   note.status==="Resolved"?"resolved":"tag"));
  section.append(el("p",note.text));
  const status=el("button",note.status==="Open"?"Resolve":"Reopen");
  status.onclick=()=>{note.status=note.status==="Open"?"Resolved":"Open";note.updatedUtc=utc();render();};
  section.append(status);
  for(const reply of note.replies||[]){
   const r=el("div",undefined,"reply");r.append(el("strong",reply.author+" · "));
   r.append(el("span",reply.text));section.append(r);
  }
  const field=el("input");field.placeholder="Reply to this comment";field.maxLength=4000;field.style.width="50%";
  const send=el("button","Reply");
  send.onclick=()=>{try{const text=field.value.trim();if(!text)throw Error("Enter a reply.");
    if((note.replies||[]).length>=50)throw Error("Reply limit reached.");
    note.replies??=[];note.replies.push({id:uid(),author:reviewer(),text,createdUtc:utc()});
    note.updatedUtc=utc();render();}catch(e){alert(e.message);}};
  section.append(field,send);root.append(section);
 }
 $("decisions").replaceChildren(...payload.signoffs.map(s=>el("p",s.reviewer+
  ": "+s.decision+" ("+new Date(s.createdUtc).toLocaleString()+") "+s.note)));
}
$("fromvideo").onclick=()=>{if(player){$("at").value=player.currentTime.toFixed(3);$("end").value=player.currentTime.toFixed(3);}};
$("add").onclick=()=>{try{
 const a=cleanTime($("at").value),b=cleanTime($("end").value);
 if(b<a)throw Error("End must be at or after start.");
 const text=$("message").value.trim();if(!text||text.length>4000)throw Error("Enter a comment under 4000 characters.");
 if(payload.comments.length>=2000)throw Error("Comment limit reached.");
 const now=utc();payload.comments.push({id:uid(),start:a,end:b,clipId:"",author:reviewer(),
  text,priority:$("priority").value,status:"Open",createdUtc:now,updatedUtc:now,replies:[]});
 $("message").value="";render();
 }catch(e){alert(e.message);}};
$("sign").onclick=()=>{try{
 const name=$("signer").value.trim();if(!name||name.length>100)throw Error("Enter signer name.");
 const note=$("decisionNote").value.trim();if(note.length>2000)throw Error("Note too long.");
 if(payload.signoffs.length>=400)throw Error("Signoff limit reached.");
 const checks=[$("checkPicture").checked,$("checkAudio").checked,
  $("checkCaptions").checked,$("checkFeedback").checked];
 if($("decision").value==="Approved"&&checks.some(x=>!x))
  throw Error("Complete all four checklist items before approving.");
 payload.signoffs.push({id:uid(),versionId:payload.versionId,reviewer:name,
  decision:$("decision").value,note,createdUtc:utc(),
  pictureChecked:checks[0],audioChecked:checks[1],
  captionsChecked:checks[2],feedbackChecked:checks[3]});render();
 }catch(e){alert(e.message);}};
$("download").onclick=()=>{
 const blob=new Blob([JSON.stringify(payload,null,2)],{type:"application/json"});
 const url=URL.createObjectURL(blob);const link=document.createElement("a");
 link.href=url;link.download="review-feedback.json";link.click();
 setTimeout(()=>URL.revokeObjectURL(url),1000);
};
render();
</script>
</body></html>
""";
        return template.Replace("%SEQUENCE%", title)
            .Replace("%VERSION%", versionName)
            .Replace("%VIDEO%", video)
            .Replace("%DATA%", data);
    }
}
