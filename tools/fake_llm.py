#!/usr/bin/env python3
"""假的 OpenAI 兼容服务：只为验证客户端的请求形状、工具循环与流式解析。

第 1 次：要一个 path_facts
第 2 次：直接 decide（wide）
之后：回一段纯文本

支持 stream=true（返回 SSE，正文按 6 字一段、工具参数按 16 字符一段）。
用法：python tools/fake_llm.py 8765
"""
import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

ROUNDS = {}
LOCK = threading.Lock()
LOG = []

USAGE = {"prompt_tokens": 100, "completion_tokens": 20, "total_tokens": 120}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length).decode("utf-8", "replace")
        try:
            body = json.loads(raw)
        except json.JSONDecodeError:
            self.send_error(400, "bad json")
            return

        stream = bool(body.get("stream"))
        has_tools = bool(body.get("tools"))
        include_usage = bool((body.get("stream_options") or {}).get("include_usage"))
        msgs = body.get("messages", [])
        with LOCK:
            # 用第一条 user 消息当会话键
            key = next((m.get("content", "")[:80] for m in msgs if m.get("role") == "user"), "x")
            n = ROUNDS.get(key, 0) + 1
            ROUNDS[key] = n
            LOG.append({"round": n, "tools": len(body.get("tools", [])),
                        "roles": [m.get("role") for m in msgs],
                        "temperature": body.get("temperature"),
                        "stream": stream, "include_usage": include_usage})

        model_name = str(body.get("model", ""))
        if not has_tools and "trunc" in model_name:
            # 模拟「撞 max_tokens 被截断」：半句正文 + finish_reason=length
            message = {
                "role": "assistant",
                "content": "整盘 48 分钟内净涨 **359.1 MB**（",
            }
            finish = "length"
        elif not has_tools and "reason" in model_name:
            # 模拟推理模型：先吐思考，再吐正文。客户端应该只显示正文 + 一句状态
            message = {
                "role": "assistant",
                "reasoning": ["让我看看", "这份材料", "该怎么写"],
                "content": "这段时间盘上净增 **+359 MB**。",
            }
            finish = "stop"
        elif not has_tools:
            # 概述请求（没有工具）：回一段固定 Markdown，用来验证「材料 → 正文 → 存盘 → 渲染」
            message = {
                "role": "assistant",
                "content": (
                    "这段时间盘上净增 **+359 MB**，主要是回收站涨了 **+307 MB**，其余都是零碎。\n\n"
                    "**主要涨了什么**\n"
                    "- **回收站**　**+307 MB**，`C:////$Recycle.Bin`。删得多、没清空。\n"
                    "- **WorkBuddy**　**+42 MB**，工作区里新增的构建产物。\n\n"
                    "**主要降了什么**\n"
                    "- **Microsoft Edge**　**−508 KB**，缓存自然回落，不用管。"
                ),
            }
            finish = "stop"
        elif n == 1:
            # 一轮里要 3 个工具：正好吃满单轮上限（验证「用满不被拒」）
            message = {
                "role": "assistant",
                "content": "先看一下这条目录的客观数据。",
                "tool_calls": [
                    {"id": "call_1", "type": "function",
                     "function": {"name": "path_facts",
                                  "arguments": json.dumps({"path": "c:\\program files"})}},
                    {"id": "call_2", "type": "function",
                     "function": {"name": "list_dir",
                                  "arguments": json.dumps({"path": "c:\\program files", "limit": 5})}},
                    {"id": "call_3", "type": "function",
                     "function": {"name": "exe_meta",
                                  "arguments": json.dumps({"path": "c:\\program files"})}},
                ],
            }
            finish = "tool_calls"
        elif n == 2:
            # 上一轮刚好用满 3 次。这里再要一个：BeginRound 没生效的话这次会被
            # 「这一轮的 3 次取证已用完」拒掉，正好验出来。
            message = {
                "role": "assistant",
                "content": "再看一眼显示名。",
                "tool_calls": [{
                    "id": "call_4",
                    "type": "function",
                    "function": {"name": "name_hints",
                                 "arguments": json.dumps({"path": "c:\\program files"})},
                }],
            }
            finish = "tool_calls"
        elif n == 3:
            message = {
                "role": "assistant",
                "content": None,
                "tool_calls": [{
                    "id": "call_2",
                    "type": "function",
                    "function": {"name": "decide", "arguments": json.dumps({
                        "form": "wide",
                        "note": "假服务：容器本身不是应用，子目录各自判（自检用）",
                    }, ensure_ascii=False)},
                }],
            }
            finish = "tool_calls"
        else:
            message = {"role": "assistant", "content": "已经下过结论了。"}
            finish = "stop"

        if stream:
            self.stream_out(message, include_usage, finish)
            return

        payload = {
            "id": "chatcmpl-fake",
            "object": "chat.completion",
            "model": body.get("model", "fake"),
            "choices": [{"index": 0, "message": message, "finish_reason": finish}],
            "usage": USAGE,
        }
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def stream_out(self, message, include_usage, finish="stop"):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()

        def sse(obj):
            chunk = "data: " + json.dumps(obj, ensure_ascii=False) + "\n\n"
            self.wfile.write(chunk.encode("utf-8"))
            self.wfile.flush()

        sse({"id": "chatcmpl-fake", "object": "chat.completion.chunk",
             "choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}}]})

        # 思考内容（推理模型）：客户端应该把它折叠成一句状态，不贴到正文里
        for piece in (message.get("reasoning") or []):
            sse({"choices": [{"index": 0, "delta": {"reasoning_content": piece}}]})
            time.sleep(0.02)

        # 正文：一截一截吐，用来验证「增量拼接」而不是「最后一次性替换」
        content = message.get("content") or ""
        for i in range(0, len(content), 6):
            sse({"choices": [{"index": 0, "delta": {"content": content[i:i + 6]}}]})
            time.sleep(0.03)

        # 工具调用：先给 id + name，参数再分段。这是标准 OpenAI 分片形状，
        # 客户端必须能按 index 把 arguments 拼回去。
        for idx, call in enumerate(message.get("tool_calls") or []):
            sse({"choices": [{"index": 0, "delta": {"tool_calls": [{
                "index": idx, "id": call["id"], "type": "function",
                "function": {"name": call["function"]["name"], "arguments": ""}}]}}]})
            args = call["function"]["arguments"]
            for i in range(0, len(args), 16):
                sse({"choices": [{"index": 0, "delta": {"tool_calls": [{
                    "index": idx, "function": {"arguments": args[i:i + 16]}}]}}]})
                time.sleep(0.02)

        # finish_reason 必须跟着 message 走：模拟截断时这里是 length，
        # 写死 stop 的话客户端的截断检测永远触发不了（自测踩过）
        sse({"choices": [{"index": 0, "delta": {}, "finish_reason": finish}]})
        if include_usage:
            sse({"choices": [], "usage": USAGE})
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()

    def do_GET(self):
        # 调试用：看看收到过什么
        data = json.dumps(LOG, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8765
    print(f"fake llm on http://127.0.0.1:{port}/v1", flush=True)
    HTTPServer(("127.0.0.1", port), Handler).serve_forever()
