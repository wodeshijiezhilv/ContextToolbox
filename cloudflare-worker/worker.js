/**
 * Altare U3 视频分享 — Cloudflare Worker 私有桶短链反代 + 内置 HTML5 播放器
 *
 * 解决两大痛点：
 *   1. 把 320+ 字符 S3 预签名长链缩成干净短链：https://v.你的域名.com/v/d30/20261226-xxxx.mp4
 *   2. 彻底突破 S3 预签名最长 7 天限制：文件存 d30/ 就 30 天一直有效，到期由 Altare 自动删除后返回 404
 *   3. 自带移动端友好 HTML5 <video> 播放页 + 下载按钮，完美支持 Range 拖动进度条
 *
 * 部署步骤（免费版每天 10 万次请求）：
 *   1. Cloudflare 控制台 -> Workers & Pages -> Create Worker -> 粘贴本文件内容并部署
 *   2. Worker -> Settings -> Variables and Secrets，添加 4 个变量（Secret）：
 *        - U3_ENDPOINT   : https://u3.altare.global
 *        - U3_BUCKET     : 你的桶名（如 your-bucket-name）
 *        - U3_ACCESS_KEY : 你的 Access Key ID
 *        - U3_SECRET_KEY : 你的 Secret Access Key
 *        （可选）U3_REGION : auto
 *   3. Worker -> Settings -> Domains & Routes -> 绑定自定义子域名（如 v.yourdomain.com）
 *   4. 在桌面端「设置 -> 短链接模式」选择「自建 Cloudflare Worker 域名」并填入 https://v.yourdomain.com
 */

const enc = new TextEncoder();

function toHex(buf) {
  return [...new Uint8Array(buf)].map(b => b.toString(16).padStart(2, "0")).join("");
}

async function sha256Hex(data) {
  const bytes = typeof data === "string" ? enc.encode(data) : data;
  return toHex(await crypto.subtle.digest("SHA-256", bytes));
}

async function hmac(keyBytes, msg) {
  const key = await crypto.subtle.importKey(
    "raw", keyBytes, { name: "HMAC", hash: "SHA-256" }, false, ["sign"]
  );
  return new Uint8Array(await crypto.subtle.sign("HMAC", key, enc.encode(msg)));
}

function awsEncode(str, encodeSlash = false) {
  return encodeURIComponent(str)
    .replace(/[!'()*]/g, c => "%" + c.charCodeAt(0).toString(16).toUpperCase())
    .replace(/%2F/g, encodeSlash ? "%2F" : "/");
}

async function signAndFetchU3(env, key, req) {
  const endpoint = (env.U3_ENDPOINT || "https://u3.altare.global").replace(/\/+$/, "");
  const region = env.U3_REGION || "auto";
  const bucket = env.U3_BUCKET;
  const method = req.method === "HEAD" ? "HEAD" : "GET";

  const epUrl = new URL(endpoint);
  const host = epUrl.host;
  const canonicalUri = awsEncode(`/${bucket}/${key.replace(/^\/+/, "")}`, false);

  const now = new Date();
  const amzDate = now.toISOString().replace(/[:-]|\.\d{3}/g, "");
  const dateStamp = amzDate.slice(0, 8);
  const payloadHash = "UNSIGNED-PAYLOAD";

  const headersToSign = {
    "host": host,
    "x-amz-content-sha256": payloadHash,
    "x-amz-date": amzDate,
  };
  const range = req.headers.get("Range");
  if (range) headersToSign["range"] = range;

  const sortedKeys = Object.keys(headersToSign).sort();
  const canonicalHeaders = sortedKeys.map(k => `${k}:${headersToSign[k].trim()}\n`).join("");
  const signedHeaders = sortedKeys.join(";");

  const canonicalRequest = [
    method, canonicalUri, "", canonicalHeaders, signedHeaders, payloadHash
  ].join("\n");

  const scope = `${dateStamp}/${region}/s3/aws4_request`;
  const stringToSign = [
    "AWS4-HMAC-SHA256", amzDate, scope, await sha256Hex(canonicalRequest)
  ].join("\n");

  const kDate = await hmac(enc.encode("AWS4" + env.U3_SECRET_KEY), dateStamp);
  const kRegion = await hmac(kDate, region);
  const kService = await hmac(kRegion, "s3");
  const kSigning = await hmac(kService, "aws4_request");
  const signature = toHex(await hmac(kSigning, stringToSign));

  const fetchHeaders = new Headers();
  fetchHeaders.set("x-amz-date", amzDate);
  fetchHeaders.set("x-amz-content-sha256", payloadHash);
  fetchHeaders.set("Authorization",
    `AWS4-HMAC-SHA256 Credential=${env.U3_ACCESS_KEY}/${scope}, SignedHeaders=${signedHeaders}, Signature=${signature}`);
  fetchHeaders.set("User-Agent", "altare-video-share-worker/1.0");
  if (range) fetchHeaders.set("Range", range);

  return fetch(`${endpoint}${canonicalUri}`, { method, headers: fetchHeaders });
}

function renderPlayerHtml(rawUrl, fileName) {
  const safeName = fileName.replace(/[&<>"']/g, c => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
  }[c]));
  return `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>${safeName}</title>
<style>
  *{box-sizing:border-box}
  body{margin:0;min-height:100vh;background:#0f172a;color:#f1f5f9;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,"Microsoft YaHei",sans-serif;display:flex;flex-direction:column;align-items:center;justify-content:center;padding:16px}
  .card{width:100%;max-width:960px;background:#1e293b;border-radius:14px;overflow:hidden;box-shadow:0 20px 50px rgba(0,0,0,.45)}
  video{width:100%;max-height:74vh;background:#000;display:block}
  .bar{padding:14px 18px;display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap}
  .name{font-size:15px;font-weight:600;word-break:break-all}
  .btn{background:#2563eb;color:#fff;text-decoration:none;padding:8px 16px;border-radius:8px;font-size:14px;font-weight:500;white-space:nowrap}
  .btn:hover{background:#1d4ed8}
</style>
</head>
<body>
  <div class="card">
    <video controls playsinline preload="metadata" src="${rawUrl}"></video>
    <div class="bar">
      <div class="name">${safeName}</div>
      <a class="btn" href="${rawUrl}" download="${safeName}">下载视频</a>
    </div>
  </div>
</body>
</html>`;
}

function safeDecodeKey(raw) {
  try {
    const key = decodeURIComponent(raw).replace(/^\/+/, "");
    if (!key || key.includes("..") || key.includes("\0")) return null;
    if (!/^(d\d+|keep)\//i.test(key)) return null;
    return key;
  } catch {
    return null;
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    // /v/<key> -> 渲染简洁播放页
    if (path.startsWith("/v/") && path.length > 3) {
      const key = safeDecodeKey(path.slice(3));
      if (!key) {
        return new Response("无效的视频路径。", {
          status: 400,
          headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" }
        });
      }
      // HEAD 探测文件是否仍在桶中（已过期删除则提示 404）并读取原文件名
      const headResp = await signAndFetchU3(env, key, new Request(request.url, { method: "HEAD" }));
      if (!headResp.ok) {
        return new Response("视频已过期或已被分享者删除。", {
          status: 404,
          headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" }
        });
      }
      const metaName = headResp.headers.get("x-amz-meta-orig-name");
      let fileName = key.split("/").pop();
      if (metaName) {
        try { fileName = decodeURIComponent(metaName); } catch { fileName = metaName; }
      }
      const rawUrl = `${url.origin}/raw/${key.split("/").map(encodeURIComponent).join("/")}`;
      return new Response(renderPlayerHtml(rawUrl, fileName), {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" }
      });
    }

    // /raw/<key> -> 直接透传视频流（支持 Range 拖动进度条）
    if (path.startsWith("/raw/") && path.length > 5) {
      const key = safeDecodeKey(path.slice(5));
      if (!key) {
        return new Response("无效的资源路径。", {
          status: 400,
          headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" }
        });
      }
      const upstream = await signAndFetchU3(env, key, request);
      const outHeaders = new Headers();
      for (const h of ["content-type", "content-length", "content-range", "accept-ranges", "etag", "last-modified"]) {
        const v = upstream.headers.get(h);
        if (v) outHeaders.set(h, v);
      }
      outHeaders.set("Cache-Control", upstream.ok ? "public, max-age=3600" : "no-store");
      return new Response(upstream.body, { status: upstream.status, headers: outHeaders });
    }

    return new Response("Altare Video Share Proxy OK", { status: 200 });
  }
};
