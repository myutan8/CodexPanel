// IntelGalleryHtml.cs —— 测智动画画廊（现代 Chromium 独立窗口，渲染完整 HTML/SVG 动效）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexPanel
{
    internal static class IntelGalleryHtml
    {
        static string JsonEscapeForScript(string json)
        {
            // 防止 JSON 字符串中的 </script> 截断页面；\u003c 对 JSON 解析等价于 '<'。
            return (json ?? "").Replace("<", "\\u003c");
        }

        static string HtmlEnc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        internal static void WriteHtml(TextWriter writer, IList<IntelHistoryBatch> batches)
        {
            var list = batches ?? new List<IntelHistoryBatch>();
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var optionSb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                int cnt = b != null && b.Results != null ? b.Results.Count : 0;
                string txt = (b != null ? (b.Time ?? "") : "") + " · " + (b != null ? (b.ModeLabel ?? b.Mode ?? "") : "") + " · " + cnt + "项";
                optionSb.Append("<option value=\"" + i + "\">" + HtmlEnc(txt) + "</option>");
            }
            writer.WriteLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>CodexPanel 测智历史 / 动画画廊</title>");
            writer.WriteLine("<style>");
            writer.WriteLine("*{box-sizing:border-box} html,body{margin:0;background:#f3f8fb;color:#1f2d3d;font-family:'Microsoft YaHei UI','Segoe UI',sans-serif;} body{padding:18px 22px 26px;}");
            writer.WriteLine("header{display:flex;align-items:flex-start;gap:14px;margin-bottom:14px;} h1{font-size:21px;margin:0 0 4px;letter-spacing:.2px;} .sub{color:#758593;font-size:12px;line-height:1.6;}");
            writer.WriteLine(".headright{margin-left:auto;display:flex;align-items:center;gap:8px;padding-top:5px;} .headright label{font-size:12px;color:#677a8a;} select{height:34px;border:1px solid #ccdde7;border-radius:8px;background:#fff;color:#243747;padding:0 10px;font-size:12px;max-width:560px;}");
            writer.WriteLine(".chips{display:flex;gap:8px;margin:6px 0 14px;flex-wrap:wrap;} .chip{border:1px solid #d2e1ea;border-radius:15px;padding:5px 13px;background:#fff;font-size:12px;color:#516474;}");
            writer.WriteLine(".grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(340px,1fr));gap:14px;} .grid.single{grid-template-columns:1fr;max-width:1450px;margin:0 auto;}");
            writer.WriteLine(".card{background:#fff;border:1px solid #d7e5ed;border-radius:10px;padding:11px 12px 10px;display:flex;flex-direction:column;min-width:0;} .card.fail{background:#fffbfa;}");
            writer.WriteLine(".chead{display:flex;align-items:center;gap:8px;margin-bottom:8px;} .name{font-size:13px;font-weight:700;color:#22313f;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;} .plan{font-size:10px;border-radius:10px;padding:2px 8px;font-weight:700;background:#e6f8f1;color:#138b70;border:1px solid #a6dfcf;} .plan.TEAM{background:#f0eafd;color:#7250b8;border-color:#cdb9f3;} .modebadge{font-size:10px;color:#708293;background:#f4f9fc;border:1px solid #d9e7ee;border-radius:5px;padding:2px 7px;white-space:nowrap;}");
            writer.WriteLine(".thumb{height:250px;border:1px solid #dbe7ee;border-radius:7px;overflow:hidden;background:#eaf6fb;display:block;width:100%;} .grid.single .thumb{height:70vh;min-height:520px;} iframe.anim{width:100%;height:100%;border:0;display:block;background:#eaf6fb;}");
            writer.WriteLine(".textbox{padding:11px 12px;overflow:hidden;background:#f7fafc;} .textbox.fail{background:#fdf0ef;border-color:#f1c7c1;} .big{font-size:16px;font-weight:700;color:#c4483a;margin:2px 0 5px;} .big.ok{color:#12856d;} .snippet{font-family:Consolas,'Microsoft YaHei UI',monospace;font-size:11px;line-height:1.6;white-space:pre-wrap;word-break:break-word;color:#3a4d5e;}");
            writer.WriteLine(".statusline{display:flex;align-items:center;gap:8px;margin-top:8px;} .status{font-size:11px;border-radius:4px;padding:2px 8px;background:#ebf8f2;color:#12856d;border:1px solid #b9e5d8;white-space:nowrap;} .status.bad{background:#fdeceb;color:#c44739;border-color:#f1c1bc;} .lat{font-size:12px;color:#35495b;font-weight:700;}");
            writer.WriteLine(".meta{font-size:11px;color:#758593;margin-top:6px;line-height:1.6;word-break:break-word;} .histfoot{margin-top:16px;color:#7d8c99;font-size:11px;} .empty{padding:30px;color:#7d8c99;text-align:center;}");
            writer.WriteLine("</style></head><body>");
            writer.WriteLine("<header><div><h1>测智历史 / 动画画廊</h1><div class=\"sub\" id=\"summary\"></div></div><div class=\"headright\"><label for=\"batchSel\">批次</label><select id=\"batchSel\">" + optionSb.ToString() + "</select></div></header>");
            writer.WriteLine("<div class=\"chips\" id=\"chips\"></div><div id=\"grid\" class=\"grid\"></div><div class=\"histfoot\">动画在隔离的 iframe 中运行（仅允许内联脚本/样式，禁止网络访问）；只读历史记录。</div>");
            for (int bi = 0; bi < list.Count; bi++)
            {
                writer.Write("<script class=\"batch-data\" type=\"application/json\" data-index=\"" + bi + "\">");
                writer.Write(JsonEscapeForScript(js.Serialize(list[bi])));
                writer.WriteLine("</script>");
            }
            writer.WriteLine("<script>");
            writer.WriteLine("function loadBatch(idx){var nodes=document.getElementsByClassName('batch-data');if(idx<0||idx>=nodes.length)return null;try{return JSON.parse(nodes[idx].textContent)||null;}catch(e){return null;}}");
            writer.WriteLine("function esc(s){return String(s==null?'':s).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/\"/g,'&quot;');}");
            writer.WriteLine("function modeText(m){var k=String(m||'').toLowerCase();if(k==='pelican')return '鹈鹕骑车 2D 动画';if(k==='logic')return '逻辑推理盲测';if(k==='custom')return '自定义 Prompt';if(k==='fingerprint')return '模型指纹检测';if(k==='pow')return '无损 PoW 测智';return m||'账号测智';}");
            writer.WriteLine("var CSP=\"<meta http-equiv=\\\"Content-Security-Policy\\\" content=\\\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline' 'unsafe-eval'; img-src data: blob:; media-src data: blob:; font-src data:;\\\">\";");
            writer.WriteLine("function withCsp(doc){doc=String(doc||'');var i=doc.search(/<head/i);if(i>=0){var e=doc.indexOf('>',i);if(e>=0)return doc.slice(0,e+1)+CSP+doc.slice(e+1);}if(/<html/i.test(doc)){return doc.replace(/<html[^>]*>/i,function(x){return x+CSP;});}return CSP+doc;}");
            writer.WriteLine("function previewDoc(r){var rep=String(r.Reply||'');var hasHtml=/<html[\\s>]/i.test(rep)||/<!doctype/i.test(rep);var hasSvg=/<svg[\\s>]/i.test(rep);if(hasHtml||hasSvg){var doc=rep;if(!hasHtml){doc='<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#eaf6fb}svg{width:100%;height:100%;display:block}</style></head><body>'+rep+'</body></html>';}return withCsp(doc);}if(r.SvgCode){return withCsp('<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#eaf6fb}svg{width:100%;height:100%;display:block}</style></head><body>'+r.SvgCode+'</body></html>');}return '';}");
            writer.WriteLine("function textSummary(r){var m=String(r.TestMode||'').toLowerCase();if(!r.Ok)return (r.Detail||r.Reply||'未返回详细错误');if(m==='logic'){var t='逻辑结论：'+(r.LogicPassed==null?'—':(r.LogicPassed?'通过':'未通过'));if(r.LogicAnswer)t+='\\n答案：'+r.LogicAnswer;if(r.Detail)t+='\\n'+r.Detail;return t;}if(m==='fingerprint'){return (r.Model?'预测模型：'+r.Model+'\\n':'')+(r.Detail||r.Reply||'');}if(m==='pow'){return 'PoW：'+(r.PowLabel||'—')+(r.Detail?'\\n'+r.Detail:'');}return r.Reply||r.Detail||'';}");
            writer.WriteLine("function makeCard(r,doc){var d=document.createElement('div');d.className='card'+(r.Ok?'':' fail');var mode=String(r.TestMode||'').toLowerCase();var head=document.createElement('div');head.className='chead';head.innerHTML='<span class=\"name\">'+esc(r.Label)+'</span><span class=\"modebadge\">'+esc(modeText(mode))+'</span><span class=\"plan '+esc(String(r.Plan||'').toUpperCase())+'\">'+esc(r.Plan||'—')+'</span>';d.appendChild(head);if(doc){var box=document.createElement('div');box.className='thumb';var f=document.createElement('iframe');f.className='anim';f.setAttribute('sandbox','allow-scripts');f.setAttribute('title',String(r.Label||'')+' animation');f.srcdoc=doc;box.appendChild(f);d.appendChild(box);}else{var box=document.createElement('div');box.className='thumb textbox'+(r.Ok?'':' fail');var title=document.createElement('div');title.className='big'+(r.Ok?' ok':'');title.textContent=r.VerdictLabel||(r.Ok?'已完成':'失败');box.appendChild(title);var sn=document.createElement('div');sn.className='snippet';var txt=textSummary(r);if(txt.length>1500)txt=txt.slice(0,1500)+'…';sn.textContent=txt;box.appendChild(sn);d.appendChild(box);}var line=document.createElement('div');line.className='statusline';line.innerHTML='<span class=\"status'+(r.Ok?'':' bad')+'\">'+(r.Ok?'已完成':'失败')+'</span><span class=\"lat\">'+(Number(r.LatencyMs||0)/1000).toFixed(1)+'s</span>';d.appendChild(line);var parts=[];if(r.Model)parts.push('模型 '+esc(r.Model));if(r.ReasoningTokens>0||r.OutputTokens>0)parts.push('推理 '+(r.ReasoningTokens||0)+' / 输出 '+(r.OutputTokens||0)+' Token');if(r.PowLabel&&r.PowLabel!=='—')parts.push('PoW '+esc(r.PowLabel));if(r.VerdictLabel&&r.Ok)parts.push(esc(r.VerdictLabel));var meta=document.createElement('div');meta.className='meta';meta.innerHTML=parts.length?parts.join(' · '):'—';d.appendChild(meta);return d;}");
            writer.WriteLine("function renderBatch(idx){");
            writer.WriteLine("  var b=loadBatch(idx);if(!b)return;");
            writer.WriteLine("  var rs=b.Results||[],ok=0,animations=0;");
            writer.WriteLine("  var grid=document.getElementById('grid');grid.innerHTML='';grid.className=rs.length===1?'grid single':'grid';");
            writer.WriteLine("  var cards=document.createDocumentFragment();");
            writer.WriteLine("  for(var i=0;i<rs.length;i++){");
            writer.WriteLine("    var r=rs[i];if(!r)continue;if(r.Ok)ok++;");
            writer.WriteLine("    var doc=previewDoc(r);if(doc)animations++;");
            writer.WriteLine("    cards.appendChild(makeCard(r,doc));");
            writer.WriteLine("  }");
            writer.WriteLine("  var fail=rs.length-ok;");
            writer.WriteLine("  document.getElementById('summary').textContent=(b.Time||'')+' · '+(b.ModeLabel||modeText(b.Mode))+(b.Model?' · 模型 '+b.Model:'')+(b.Effort?' · 档位 '+b.Effort:'')+' · 共 '+rs.length+' 个账号 · 成功 '+ok+' / 失败 '+fail;");
            writer.WriteLine("  var chips=document.getElementById('chips');chips.innerHTML='<span class=\"chip\">全部 '+rs.length+'</span><span class=\"chip\">成功 '+ok+'</span><span class=\"chip\">失败 '+fail+'</span><span class=\"chip\">含动画 '+animations+'</span>';");
            writer.WriteLine("  grid.appendChild(cards);");
            writer.WriteLine("}");
            writer.WriteLine("var sel=document.getElementById('batchSel');sel.onchange=function(){renderBatch(Number(sel.value)||0);};var batchCount=document.getElementsByClassName('batch-data').length;if(batchCount)renderBatch(0);else document.getElementById('grid').innerHTML='<div class=\"empty\">暂无历史记录</div>';");
            writer.WriteLine("</script></body></html>");
        }

        public static string FindChromiumAppExe()
        {
            string[] cands = new[]
            {
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") + "\\Microsoft\\Edge\\Application\\msedge.exe",
                Environment.GetEnvironmentVariable("ProgramFiles") + "\\Microsoft\\Edge\\Application\\msedge.exe",
                Environment.GetEnvironmentVariable("ProgramFiles") + "\\Google\\Chrome\\Application\\chrome.exe",
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") + "\\Google\\Chrome\\Application\\chrome.exe"
            };
            foreach (var c in cands) { try { if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c; } catch { } }
            return null;
        }

        public static void CleanupOldTempFiles(string dataRoot)
        {
            try
            {
                string root = string.IsNullOrEmpty(dataRoot)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel")
                    : dataRoot;
                CleanupTempFiles(Path.Combine(root, "temp_gallery"));
            }
            catch { }
        }

        internal static string WriteTempFile(IList<IntelHistoryBatch> batches, string prefix, string dataRoot)
        {
            string root = string.IsNullOrEmpty(dataRoot)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexPanel")
                : dataRoot;
            string dir = Path.Combine(root, "temp_gallery");
            Directory.CreateDirectory(dir);
            CleanupOldTempFiles(root);
            string path = Path.Combine(dir, prefix + Guid.NewGuid().ToString("N") + ".html");
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 8192))
                    WriteHtml(writer, batches);
                return path;
            }
            catch
            {
                try { File.Delete(path); } catch { }
                throw;
            }
        }

        public static bool OpenInAppWindow(IList<IntelHistoryBatch> batches, string prefix, string dataRoot, out string error)
        {
            error = "";
            try
            {
                string path = WriteTempFile(batches, prefix, dataRoot);
                string exe = FindChromiumAppExe();
                ProcessStartInfo psi;
                if (!string.IsNullOrEmpty(exe))
                {
                    string uri = new Uri(path).AbsoluteUri;
                    psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = "--app=\"" + uri + "\" --window-size=1320,900",
                        UseShellExecute = false
                    };
                }
                else
                {
                    psi = new ProcessStartInfo { FileName = path, UseShellExecute = true };
                }
                using (Process.Start(psi)) { }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        static void CleanupTempFiles(string dir)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles("CodexPanel-intel-*.html")
                    .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                for (int i = 0; i < files.Count; i++)
                {
                    if (i >= 8 || files[i].LastWriteTimeUtc < cutoff)
                    {
                        try { files[i].Delete(); } catch { }
                    }
                }
                // 清理旧版本直接写在系统 %TEMP% 下的同名前缀文件（只清超过 24 小时的）。
                try
                {
                    string oldTemp = Path.GetTempPath();
                    foreach (var f in Directory.GetFiles(oldTemp, "CodexPanel-intel-*.html"))
                    {
                        try
                        {
                            var fi = new FileInfo(f);
                            if (fi.LastWriteTimeUtc < cutoff) fi.Delete();
                        }
                        catch { }
                    }
                }
                catch { }
            }
            catch { }
        }
    }
}
