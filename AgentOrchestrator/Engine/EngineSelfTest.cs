using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentOrchestrator.Engine;

public static class EngineSelfTest
{
    public static void Run()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        // 1. ThinkSplitter: inline tags across chunk boundaries + auto-open detection
        var sp = new ThinkSplitter(false);
        var p1 = sp.Feed("Hello<thi");
        var p2 = sp.Feed("nk>abc</thi");
        var p3 = sp.Feed("nk>world");
        var p4 = sp.Flush();
        var combined = p1.Concat(p2).Concat(p3).Concat(p4).ToList();
        Check(string.Concat(combined.Where(x => x.Kind == "thinking").Select(x => x.Text)) == "abc", "ThinkSplitter thinking mismatch.");
        Check(string.Concat(combined.Where(x => x.Kind == "text").Select(x => x.Text)) == "Helloworld", "ThinkSplitter text mismatch.");

        var spAuto = new ThinkSplitter(null);
        var a1 = spAuto.Feed("deep thought</think>answer");
        var a2 = spAuto.Flush();
        var aAll = a1.Concat(a2).ToList();
        Check(string.Concat(aAll.Where(x => x.Kind == "thinking").Select(x => x.Text)) == "deep thought", "ThinkSplitter auto thinking failed.");
        Check(string.Concat(aAll.Where(x => x.Kind == "text").Select(x => x.Text)) == "answer", "ThinkSplitter auto answer failed.");

        // 2. JsonExtractor: lossless comments, trailing commas, smart quotes, multiple drafts, unfinished throws IncompleteReplyException
        var parsed = JsonExtractor.ExtractJson("""
            <think>{"draft": 1}</think>
            First draft: {"a": 1}
            Final:
            ```json
            {
              // comment
              “ok”: true,
              "note": "line1
            line2",
              "items": [1, 2,],
            }
            ```
            """);
        Check(parsed["ok"]?.GetValue<bool>() == true && parsed["items"]?.AsArray().Count == 2, "JsonExtractor repair failed.");

        var threwIncomplete = false;
        try { JsonExtractor.ExtractJson("""{"complete": 1} {"unfinished": """); }
        catch (IncompleteReplyException) { threwIncomplete = true; }
        Check(threwIncomplete, "JsonExtractor did not throw IncompleteReplyException on unfinished object.");

        // 3. Looping detection
        Check(!ReasoningUtils.Looping("short"), "Looping false positive on short.");
        Check(ReasoningUtils.Looping(string.Concat(Enumerable.Repeat("abcd", 200))), "Looping missed repeated 4-char unit.");
        Check(!ReasoningUtils.Looping(new string('x', 799) + "y"), "Looping false positive on non-periodic tail.");

        // 4. PathGuards
        var root = Path.Combine(Path.GetTempPath(), $"ao-engine-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var okPath = PathGuards.PathIsAllowed("src/app.cs", ["src/*.cs"], root);
            Check(okPath.EndsWith("app.cs", StringComparison.OrdinalIgnoreCase), "PathIsAllowed rejected valid path.");

            var blockedDot = false;
            try { PathGuards.PathIsAllowed(".git/config", ["**/*"], root); }
            catch (WorkflowException) { blockedDot = true; }
            Check(blockedDot, "PathIsAllowed allowed dotfile.");

            var blockedProtected = false;
            try { PathGuards.PathIsAllowed("STATE.md", ["*"], root); }
            catch (WorkflowException) { blockedProtected = true; }
            Check(blockedProtected, "PathIsAllowed allowed STATE.md.");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }

        // 5. SlimToolResults
        var msgs = new List<EngineMessage> { new() { Role = "user", Content = "task" } };
        for (var i = 0; i < 8; i++)
        {
            msgs.Add(new EngineMessage
            {
                Role = "assistant",
                Content = "",
                ToolCalls = [new ToolCallRecord { Id = $"c{i}", Function = new ToolCallFunction { Name = "read_file", Arguments = $"{{\"path\":\"f{i}.txt\"}}" } }]
            });
            msgs.Add(new EngineMessage
            {
                Role = "tool",
                ToolCallId = $"c{i}",
                Content = new string('z', WorkflowConstants.StubOver + 100)
            });
        }
        var slimmed = ContextAndHistory.SlimToolResults(msgs, nCtx: null);
        Check(slimmed[2].Content.Contains("left out to save context", StringComparison.Ordinal) &&
              slimmed[^1].Content.Length == WorkflowConstants.StubOver + 100,
            "SlimToolResults did not slim older tool results while keeping recent rounds.");

        // 6. ApiClient SSE streaming against local loopback HttpListener
        TestLoopbackSse();

        // 7. Stage 3: LlamaManager (GGUF parser, args, compatibility, stem)
        TestLlamaManager();

        // 8. Stage 3: WebAndMathTools (SSRF URL guard, HTML text cleanup, math evaluator)
        TestWebAndMath();

        // 9. Stage 3: CodeTools (path safety, file ops, cap_result, command helpers)
        TestCodeTools();

        // 10. Stage 4: ConfigAndRoles (workers, fallback, reasoning/effort, JSON repair)
        TestConfigAndRoles();

        // 11. Stage 4: TextToolCallRecovery
        TestTextToolCallRecovery();

        // 12. Stage 4: WorkflowFilesHelper & Unified Diff
        TestWorkflowFilesAndDiff();

        // 13. Stage 4: End-to-end RunChatAsync & RunCodeAsync via loopback OpenAI SSE server
        TestEndToEndChatAndCodeLoopback();

        // 14. OpenAiOrchestratorService: models list, multimodal parsing, Hub contracts, auto/fast/vision, and VRAM unload
        TestOpenAiOrchestrator();

        // 15. Heavy/MoE LlamaManager validation + Native MCP client config, schema, and loopback HTTP transport
        TestHeavyModelsAndMcp();

        // 16. Adaptive token calibration, 80% auto-compaction, universal tool capping, and disk working-state flush/rehydration
        TestWorkingMemoryAndAdaptiveCompaction();

        // 17. Composite .strata discovery, capability probing, CLI arg/config generation, and engine routing
        TestStrataSupport();
    }

    private static void TestLoopbackSse()
    {
        static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }

                if (ctx.Request.Url?.AbsolutePath == "/models")
                {
                    var modelsBytes = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"test-model\",\"context_length\":32768}]}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = modelsBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(modelsBytes).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                ctx.Response.ContentType = "text/event-stream";
                var sse =
                    "data: {\"choices\":[{\"delta\":{\"content\":\"<thi\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"nk>plan</think>Hello\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"!\",\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\n" +
                    "data: [DONE]\n\n";
                var bytes = Encoding.UTF8.GetBytes(sse);
                await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                ctx.Response.Close();
                break;
            }
        });

        var events = new List<(string Name, JsonObject Data)>();
        var sink = new CallbackWorkflowSink((name, data) => events.Add((name, data)));
        var client = new ApiClient(new RoleEndpointConfig
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            ApiKey = "test-key",
            Model = "test-model",
            Role = "planner",
            Title = "Planner"
        }, sink);

        var reply = client.CompleteAsync(
            "test-model",
            [new EngineMessage { Role = "user", Content = "hi" }],
            new JsonObject { ["max_tokens"] = 100 },
            eventsEnabled: true).GetAwaiter().GetResult();

        serverTask.GetAwaiter().GetResult();

        if (reply.ReasoningContent != "plan" || reply.Content != "Hello!" || reply.ToolCalls?.Count != 1 || reply.ToolCalls[0].Function.Name != "read_file")
            throw new InvalidOperationException("ApiClient SSE streaming failed to reassemble reasoning, text, or tool call.");
        if (!events.Any(e => e.Name == "usage") || !events.Any(e => e.Name == "done"))
            throw new InvalidOperationException("ApiClient SSE streaming missed usage or done event.");
    }

    private static void TestLlamaManager()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        Check(LlamaManager.ModelStem("Qwen3-30B-A3B-Q4_K_M-00001-of-00003.gguf") == "qwen330ba3b", "ModelStem split+quant strip failed.");
        Check(LlamaManager.NotWeights("mmproj-model-f16.gguf"), "NotWeights missed mmproj.");
        Check(!LlamaManager.NotWeights("qwen3-q4_k_m.gguf"), "NotWeights flagged main weights.");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"ao-gguf-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var ggufPath = Path.Combine(tmpDir, "test-model-Q4_K_M.gguf");
            WriteSyntheticGguf(ggufPath);

            var tensors = new List<string>();
            var meta = LlamaManager.ReadGgufMetadata(ggufPath, tensors);
            Check(meta["general.architecture"] as string == "qwen3", "GGUF architecture mismatch.");
            Check(Convert.ToInt32(meta["qwen3.block_count"]) == 32, "GGUF block_count mismatch.");
            Check(tensors.Contains("blk.0.nextn.eh_proj.weight"), "GGUF tensor reader missed MTP tensor.");
            Check(LlamaManager.BuiltinMtp(ggufPath) == true, "BuiltinMtp failed to detect nextn tensor.");

            var autoLoad = new JsonObject
            {
                ["file"] = ggufPath,
                ["max_seq_length"] = 32768,
                ["gpu_layers"] = 99
            };
            var args = LlamaManager.LlamaArgs(ggufPath, autoLoad, 8899);
            Check(args.Contains("-m") && args.Contains(ggufPath) && args.Contains("32768") && args.Contains("8899"),
                "LlamaArgs missing expected flags.");

            var compatSame = LlamaManager.LlamaCompatible(args, args);
            Check(compatSame.Usable && !compatSame.NoThinking, "LlamaCompatible rejected identical args.");

            var smallerCtx = new JsonObject
            {
                ["file"] = ggufPath,
                ["max_seq_length"] = 16384,
                ["gpu_layers"] = 99,
                ["reasoning_budget"] = 0
            };
            var wantedSmaller = LlamaManager.LlamaArgs(ggufPath, smallerCtx, 8899);
            var compatSmaller = LlamaManager.LlamaCompatible(args, wantedSmaller);
            Check(compatSmaller.Usable && compatSmaller.NoThinking, "LlamaCompatible did not allow smaller ctx / noThinking delta.");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch (IOException) { }
        }
    }

    private static void WriteSyntheticGguf(string path)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        void WriteStr(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            bw.Write((ulong)b.Length);
            bw.Write(b);
        }

        bw.Write(Encoding.ASCII.GetBytes("GGUF"));
        bw.Write((uint)3); // version 3
        bw.Write((ulong)1); // tensor count
        bw.Write((ulong)3); // kv count

        // KV 1: general.architecture = "qwen3" (type 8 = string)
        WriteStr("general.architecture");
        bw.Write((uint)8);
        WriteStr("qwen3");

        // KV 2: qwen3.block_count = 32 (type 4 = uint32)
        WriteStr("qwen3.block_count");
        bw.Write((uint)4);
        bw.Write((uint)32);

        // KV 3: qwen3.nextn_predict_layers = 1 (type 4 = uint32)
        WriteStr("qwen3.nextn_predict_layers");
        bw.Write((uint)4);
        bw.Write((uint)1);

        // Tensor 1: "blk.0.nextn.eh_proj.weight", n_dims=1, dim[0]=4, type=0, offset=0
        WriteStr("blk.0.nextn.eh_proj.weight");
        bw.Write((uint)1);
        bw.Write((ulong)4);
        bw.Write((uint)0);
        bw.Write((ulong)0);
    }

    private static void TestWebAndMath()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        foreach (var badUrl in new[] { "file:///C:/Windows/win.ini", "http://127.0.0.1:8080/", "http://169.254.169.254/latest/meta-data/" })
        {
            var blocked = false;
            try { WebAndMathTools.PublicUrlAsync(badUrl).GetAwaiter().GetResult(); }
            catch (WorkflowException) { blocked = true; }
            Check(blocked, $"PublicUrlAsync failed to block {badUrl}");
        }

        Check(!WebAndMathTools.IsGlobalIp(IPAddress.Parse("10.0.0.1")), "IsGlobalIp allowed 10/8.");
        Check(!WebAndMathTools.IsGlobalIp(IPAddress.Parse("100.64.1.1")), "IsGlobalIp allowed CGNAT.");
        Check(!WebAndMathTools.IsGlobalIp(IPAddress.Parse("fc00::1")), "IsGlobalIp allowed ULA IPv6.");
        Check(WebAndMathTools.IsGlobalIp(IPAddress.Parse("93.184.216.34")), "IsGlobalIp rejected public IPv4.");

        var html = "<html><head><script>secret()</script><style>p{}</style></head><body><h1>Title</h1><p>Hello &amp; <b>world</b></p></body></html>";
        var cleaned = WebAndMathTools.HtmlText(html);
        Check(cleaned.Contains("Title", StringComparison.Ordinal)
              && cleaned.Contains("Hello & world", StringComparison.Ordinal)
              && !cleaned.Contains("secret", StringComparison.Ordinal),
            $"HtmlText failed: {cleaned}");

        Check(WebAndMathTools.EvaluateMath("2 + 3 * 4") == "14", "EvaluateMath precedence failed.");
        Check(WebAndMathTools.EvaluateMath("7 // 2 + 2 ** 3") == "11", "EvaluateMath floor-div/pow failed.");
        Check(WebAndMathTools.EvaluateMath("sqrt(16) + min(10, 3)") == "7", "EvaluateMath functions failed.");

        var mathRejected = false;
        try { WebAndMathTools.EvaluateMath("__import__('os')"); }
        catch (WorkflowException) { mathRejected = true; }
        Check(mathRejected, "EvaluateMath did not reject unsafe input.");
    }

    private static void TestCodeTools()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        var root = Path.Combine(Path.GetTempPath(), $"ao-codetools-test-{Guid.NewGuid():N}");
        var roDir = Path.Combine(root, "ro");
        Directory.CreateDirectory(roDir);
        try
        {
            List<FolderGrant> grants =
            [
                new() { Path = root, Access = "write" },
                new() { Path = roDir, Access = "read" }
            ];

            Check(CodeTools.WriteFile(grants, "src/hello.txt", "line1\nline2\nline3") == "OK", "WriteFile failed.");
            Check(CodeTools.ReplaceText(grants, "src/hello.txt", "line2", "LINE_TWO") == "OK", "ReplaceText failed.");
            Check(CodeTools.ReplaceText(grants, "src/hello.txt", "missing", "x").StartsWith("ERROR:", StringComparison.Ordinal),
                "ReplaceText did not report missing match.");

            var read = CodeTools.ReadFile(grants, "src/hello.txt", offset: 2, limit: 1);
            Check(read.Contains("LINE_TWO", StringComparison.Ordinal) && read.Contains("offset=3", StringComparison.Ordinal),
                $"ReadFile window failed: {read}");

            var search = CodeTools.SearchFiles(grants, "LINE_TWO");
            Check(search.Contains("src/hello.txt:2: LINE_TWO", StringComparison.Ordinal), $"SearchFiles failed: {search}");

            var list = CodeTools.ListFiles(grants);
            Check(list.Contains("src/hello.txt", StringComparison.Ordinal), $"ListFiles failed: {list}");

            var roBlocked = false;
            try { CodeTools.WriteFile(grants, "ro/nope.txt", "x"); }
            catch (WorkflowException) { roBlocked = true; }
            Check(roBlocked, "CodePath allowed writing into read-only inner grant.");

            var gitBlocked = false;
            try { CodeTools.CodePath(".git/config", grants, write: false); }
            catch (WorkflowException) { gitBlocked = true; }
            Check(gitBlocked, "CodePath allowed reading .git.");

            File.WriteAllText(Path.Combine(root, "PROJECT.md"), "# proj\n", Encoding.UTF8);
            var markerBlocked = false;
            try { CodeTools.WriteFile(grants, "STATE.md", "tamper"); }
            catch (WorkflowException) { markerBlocked = true; }
            Check(markerBlocked, "CodePath allowed overwriting STATE.md inside orchestrator project.");

            // CapResult tests
            var longLines = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"L{i:D3}_" + new string('a', 40)));
            var cappedRead = CodeTools.CapResult("read_file", longLines, new JsonObject { ["offset"] = 10 }, 1024);
            Check(cappedRead.Contains("read on with offset=", StringComparison.Ordinal) && cappedRead.Length < longLines.Length,
                "CapResult read_file truncation failed.");

            var longCmd = new string('H', 1000) + new string('M', 2000) + new string('T', 1000);
            var cappedCmd = CodeTools.CapResult("run_command", longCmd, null, 1024);
            Check(cappedCmd.Contains("characters cut", StringComparison.Ordinal) && cappedCmd.StartsWith("HHH", StringComparison.Ordinal) && cappedCmd.EndsWith("TTT", StringComparison.Ordinal),
                "CapResult run_command head/tail truncation failed.");

            Check(CodeTools.CommandKey("& 'C:\\Tools\\Node.EXE' --version") == "node", "CommandKey failed.");
            Check(CodeTools.StartsServer("npm run dev") && !CodeTools.StartsServer("npm run build"), "StartsServer detection failed.");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static int AllocateLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static void TestConfigAndRoles()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        var warnings = new List<string>();
        var cfg = new JsonObject
        {
            ["custom_workers"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "ui-spec",
                    ["title"] = "UI Specialist",
                    ["kind"] = "specialist",
                    ["base_url"] = "https://openrouter.ai/api/v1",
                    ["model"] = "qwen/qwen3-coder",
                    ["system_prompt"] = "Focus on UI.",
                    ["description"] = "Builds clean interfaces"
                },
                new JsonObject
                {
                    ["id"] = "planner", // reserved!
                    ["title"] = "Bad",
                    ["kind"] = "specialist",
                    ["base_url"] = "http://localhost:8080/v1",
                    ["model"] = "m",
                    ["system_prompt"] = "x",
                    ["description"] = "d"
                }
            },
            ["roles"] = new JsonObject
            {
                ["planner"] = new JsonObject
                {
                    ["base_url"] = "https://openrouter.ai/api/v1",
                    ["api_key"] = "dummy-key",
                    ["model"] = "test/model",
                    ["sampling"] = new JsonObject
                    {
                        ["temperature"] = 0.2,
                        ["enable_thinking"] = false
                    }
                },
                ["reviewer"] = new JsonObject
                {
                    ["same_as"] = "planner"
                }
            }
        };

        var workers = ConfigAndRoles.CustomWorkers(cfg, w => warnings.Add(w));
        Check(workers.Count == 1 && workers[0]["id"]?.ToString() == "ui-spec", "CustomWorkers validation failed.");
        Check(warnings.Count == 1 && warnings[0].Contains("reserved", StringComparison.Ordinal), "CustomWorkers missing warning on reserved id.");
        Check(ConfigAndRoles.SpecialistTitles(cfg).SequenceEqual(["UI Specialist"]), "SpecialistTitles mismatch.");

        var taskObj = new JsonObject { ["worker"] = "UI Specialist" };
        Check(ConfigAndRoles.FindSpecialist(taskObj, workers)?["id"]?.ToString() == "ui-spec", "FindSpecialist mismatch.");

        var revRole = ConfigAndRoles.RoleConfig(cfg, "reviewer");
        Check(revRole?["model"]?.ToString() == "test/model", "RoleConfig same_as planner fallback failed.");

        var (openRouterClient, openRouterSampling) = ConfigAndRoles.RoleSettings(cfg, "planner");
        var openRouterReq = openRouterClient.RequestDefaults(openRouterSampling);
        Check(openRouterReq["reasoning"]?["effort"]?.ToString() == "none", "OpenRouter disable thinking translation failed.");

        var withEffort = ConfigAndRoles.WithEffort(cfg, new JsonObject { ["effort"] = "high" });
        Check(withEffort["turn_effort"]?["reasoning_effort"]?.ToString() == "high", "WithEffort failed.");

        // Local auto_load reasoning_effort -> chat_template_kwargs
        var localClient = new ApiClient(new RoleEndpointConfig
        {
            BaseUrl = "http://127.0.0.1:8899/v1",
            ApiKey = "no-key",
            LlamaPort = 8899,
            AutoLoad = new JsonObject { ["model_path"] = "m.gguf" }
        });
        var localDefaults = localClient.RequestDefaults(new JsonObject
        {
            ["enable_thinking"] = true,
            ["reasoning_effort"] = "medium"
        });
        Check(localDefaults["chat_template_kwargs"]?["enable_thinking"]?.GetValue<bool>() == true
              && localDefaults["chat_template_kwargs"]?["reasoning_effort"]?.ToString() == "medium",
            "Local llama.cpp chat_template_kwargs translation failed.");

        // ExtractJsonWithRepairAsync via loopback repair endpoint
        var port = AllocateLoopbackPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var repairServerTask = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }

                if (ctx.Request.Url?.AbsolutePath == "/models")
                {
                    var modelsBytes = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"repair-model\",\"context_length\":32768}]}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = modelsBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(modelsBytes).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                _ = await reader.ReadToEndAsync().ConfigureAwait(false);
                var replyPayload = new JsonObject
                {
                    ["choices"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["index"] = 0,
                            ["finish_reason"] = "stop",
                            ["message"] = new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = "{\"status\":\"COMPLETE\",\"summary\":\"repaired\"}"
                            }
                        }
                    }
                };
                var bytes = Encoding.UTF8.GetBytes(replyPayload.ToJsonString());
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                ctx.Response.Close();
                break;
            }
        });

        var repairCfg = new JsonObject
        {
            ["roles"] = new JsonObject
            {
                ["planner"] = new JsonObject
                {
                    ["base_url"] = $"http://127.0.0.1:{port}",
                    ["api_key"] = "test-key",
                    ["model"] = "repair-model"
                }
            }
        };
        var (repairedObj, _) = ConfigAndRoles.ExtractJsonWithRepairAsync(
            repairCfg,
            "planner",
            "{broken json without quote",
            NullWorkflowSink.Instance).GetAwaiter().GetResult();
        repairServerTask.GetAwaiter().GetResult();
        Check(repairedObj["status"]?.ToString() == "COMPLETE" && repairedObj["summary"]?.ToString() == "repaired",
            "ExtractJsonWithRepairAsync failed.");
    }

    private static void TestTextToolCallRecovery()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        var prose = """
            Let me check that file first:
            {"name": "read_file", "arguments": {"path": "src/main.ts"}}
            Wait also blocked tool:
            {"name": "secret_tool", "arguments": {"x": 1}}
            And a normal JSON object without name/arguments: {"hello": "world"}
            """;

        var allowed = new HashSet<string>(StringComparer.Ordinal) { "read_file", "write_file" };
        var calls = TextToolCallRecovery.Extract(prose, allowed);
        Check(calls.Count == 1 && calls[0].Function.Name == "read_file", "TextToolCallRecovery extracted wrong calls.");
        Check(TextToolCallRecovery.HasValidObjectArguments(calls[0].Function.Arguments), "Valid args flagged invalid.");
        Check(!TextToolCallRecovery.HasValidObjectArguments("{bad"), "Malformed args flagged valid.");
    }

    private static void TestWorkflowFilesAndDiff()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        // Picture call expansion & PlainPictures
        var picLine = ImageAndExtras.PictureLine + "1024x1024, seed 42, Prompt: A calm fjord at dawn";
        var chatReq = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "Draw a fjord" },
                new JsonObject { ["role"] = "assistant", ["content"] = picLine },
                new JsonObject { ["role"] = "user", ["content"] = "Make it brighter" }
            }
        };
        var expanded = ImageAndExtras.ChatMessages(chatReq, picturesAsCalls: true);
        Check(expanded.Count == 4 && expanded[1].ToolCalls?[0].Function.Name == "generate_image" && expanded[2].Role == "tool",
            "ChatMessages picture expansion failed.");
        var plain = ImageAndExtras.PlainPictures(expanded);
        Check(plain.Count == 3 && plain[1].Role == "assistant" && plain[1].Content.Contains("I called generate_image", StringComparison.Ordinal),
            "PlainPictures compression failed.");

        // MakeDiff & SmallChange
        var before = new Dictionary<string, string?> { ["app.js"] = "a\nb\nc\n" };
        var afterSmall = new Dictionary<string, string?> { ["app.js"] = "a\nB\nc\n" };
        var afterNewFile = new Dictionary<string, string?> { ["app.js"] = "a\nb\nc\n", ["extra.js"] = "1\n" };
        var diff = WorkflowFilesHelper.MakeDiff(before, afterSmall);
        Check(diff.Contains("--- a/app.js", StringComparison.Ordinal)
              && diff.Contains("+++ b/app.js", StringComparison.Ordinal)
              && diff.Contains("-b\n+B", StringComparison.Ordinal),
            $"MakeDiff output unexpected:\n{diff}");
        Check(WorkflowFilesHelper.SmallChange(before, afterSmall, 40), "SmallChange rejected single-line edit.");
        Check(!WorkflowFilesHelper.SmallChange(before, afterNewFile, 40), "SmallChange allowed newly added file.");

        // WriteAtomic, RecordProgress, RecordComplete, StripComplete, ReopenIfComplete
        var tmpDir = Path.Combine(Path.GetTempPath(), $"ao-workflow-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var events = new List<string>();
            var sink = new CallbackWorkflowSink((name, _) => events.Add(name));

            var progressRes = WorkflowFilesHelper.RecordProgress(tmpDir, "Add parser", "All cases green", sink);
            Check(progressRes.Contains("DONE SO FAR (STATE.md): Add parser", StringComparison.Ordinal),
                $"RecordProgress unexpected return: {progressRes}");
            Check(events.Contains("task") && events.Contains("task_end") && events.Contains("task_start"),
                "RecordProgress did not emit task events.");

            WorkflowFilesHelper.RecordComplete(tmpDir, "Goal reached", sink);
            Check(events.Contains("complete"), "RecordComplete missed complete event.");
            var stateText = PromptLoader.LoadText(Path.Combine(tmpDir, "STATE.md"));
            Check(stateText.Contains(WorkflowFilesHelper.CompleteHeading, StringComparison.Ordinal),
                "RecordComplete did not write heading.");

            WorkflowFilesHelper.ReopenIfComplete(tmpDir);
            var reopened = PromptLoader.LoadText(Path.Combine(tmpDir, "STATE.md"));
            Check(!reopened.Contains(WorkflowFilesHelper.CompleteHeading, StringComparison.Ordinal)
                  && reopened.Contains("## Done: Add parser", StringComparison.Ordinal),
                "ReopenIfComplete failed.");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch (IOException) { }
        }
    }

    private static void TestEndToEndChatAndCodeLoopback()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        var port = AllocateLoopbackPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var streamStep = 0;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }

                if (ctx.Request.Url?.AbsolutePath == "/models")
                {
                    var modelsBytes = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"loop-model\",\"context_length\":32768}]}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = modelsBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(modelsBytes, cts.Token).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var reqRaw = await reader.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                var reqObj = JsonNode.Parse(reqRaw)?.AsObject() ?? new JsonObject();
                var isStream = reqObj["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb;

                if (isStream)
                {
                    var idx = Interlocked.Increment(ref streamStep);
                    ctx.Response.ContentType = "text/event-stream";
                    string sse;
                    if (idx == 1)
                    {
                        // RunChatAsync reply
                        sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Chat answer ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4}}\n\n" +
                              "data: [DONE]\n\n";
                    }
                    else if (idx == 2)
                    {
                        // RunCodeAsync step 1: invoke write_file
                        var argsJson = "{\"path\":\"note.txt\",\"content\":\"hello from csharp\"}".Replace("\"", "\\\"");
                        sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_w\",\"function\":{{\"name\":\"write_file\",\"arguments\":\"{argsJson}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":20,\"completion_tokens\":8}}}}\n\n" +
                              "data: [DONE]\n\n";
                    }
                    else
                    {
                        // RunCodeAsync step 2: final reply
                        sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Wrote note.txt.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":5}}\n\n" +
                              "data: [DONE]\n\n";
                    }
                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    // ChatTitleAsync non-stream reply
                    ctx.Response.ContentType = "application/json";
                    var payload = new JsonObject
                    {
                        ["choices"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["finish_reason"] = "stop",
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = "Quick Note Write"
                                }
                            }
                        }
                    };
                    var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                }
                ctx.Response.Close();
            }
        }, cts.Token);

        var projRoot = Path.Combine(Path.GetTempPath(), $"ao-e2e-proj-{Guid.NewGuid():N}");
        var wfRoot = Path.Combine(Path.GetTempPath(), $"ao-e2e-wf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projRoot);
        Directory.CreateDirectory(wfRoot);
        try
        {
            var cfg = new JsonObject
            {
                ["roles"] = new JsonObject
                {
                    ["planner"] = new JsonObject
                    {
                        ["base_url"] = $"http://127.0.0.1:{port}",
                        ["api_key"] = "test-key",
                        ["model"] = "loop-model",
                        ["sampling"] = new JsonObject { ["max_tokens"] = 256 }
                    }
                }
            };

            var chatEvents = new List<(string Name, JsonObject Data)>();
            var chatSink = new CallbackWorkflowSink((n, d) => chatEvents.Add((n, d)));
            var chatReq = new JsonObject
            {
                ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Say ok" } }
            };
            var rcChat = ChatAndCodeWorkflow.RunChatAsync(cfg, chatReq, new TurnInteractionBridge(), chatSink, wfRoot, cts.Token)
                .GetAwaiter().GetResult();
            Check(rcChat == 0, "RunChatAsync returned non-zero.");
            var chatReply = chatEvents.LastOrDefault(e => e.Name == "chat_reply").Data?["text"]?.ToString();
            Check(chatReply == "Chat answer ok", $"RunChatAsync reply mismatch: {chatReply}");

            var codeEvents = new List<(string Name, JsonObject Data)>();
            var codeSink = new CallbackWorkflowSink((n, d) => codeEvents.Add((n, d)));
            var codeReq = new JsonObject
            {
                ["action"] = "chat",
                ["title"] = true,
                ["folders"] = new JsonArray { new JsonObject { ["path"] = projRoot, ["access"] = "write" } },
                ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Write note.txt" } }
            };
            var rcCode = ChatAndCodeWorkflow.RunCodeAsync(cfg, codeReq, new TurnInteractionBridge(), codeSink, wfRoot, cts.Token)
                .GetAwaiter().GetResult();
            Check(rcCode == 0, "RunCodeAsync returned non-zero.");
            var notePath = Path.Combine(projRoot, "note.txt");
            Check(File.Exists(notePath) && File.ReadAllText(notePath).TrimEnd() == "hello from csharp",
                "RunCodeAsync write_file did not create expected note.txt.");
            var codeReply = codeEvents.LastOrDefault(e => e.Name == "code_reply").Data?["text"]?.ToString();
            var titleEv = codeEvents.LastOrDefault(e => e.Name == "chat_title").Data?["text"]?.ToString();
            Check(codeReply == "Wrote note.txt." && titleEv == "Quick Note Write",
                $"RunCodeAsync reply/title mismatch: reply='{codeReply}', title='{titleEv}'");
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); listener.Close(); } catch { }
            try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            try { Directory.Delete(projRoot, true); } catch (IOException) { }
            try { Directory.Delete(wfRoot, true); } catch (IOException) { }
        }
    }

    private static void TestOpenAiOrchestrator()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        // 1. Models payload & mode resolution
        Check(OpenAiOrchestratorService.ResolveMode("agent-orchestrator-auto") == OpenAiOrchestratorService.ModeAuto &&
              OpenAiOrchestratorService.ResolveMode("auto") == OpenAiOrchestratorService.ModeAuto &&
              OpenAiOrchestratorService.ResolveMode("agent-orchestrator-fast") == OpenAiOrchestratorService.ModeFast &&
              OpenAiOrchestratorService.ResolveMode("agent-orchestrator-vision") == OpenAiOrchestratorService.ModeVision &&
              OpenAiOrchestratorService.ResolveMode("planner") is null,
            "OpenAiOrchestratorService.ResolveMode failed.");

        var listJson = System.Text.Json.JsonSerializer.Serialize(
            OpenAiOrchestratorService.BuildModelsPayload(
                config: null,
                cardRoles: [("planner", "Planner"), ("reviewer", "Reviewer")],
                imageModels: null));
        var listNode = JsonNode.Parse(listJson)!;
        var ids = listNode["data"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();
        Check(ids.Contains(OpenAiOrchestratorService.ModeAuto) &&
              ids.Contains(OpenAiOrchestratorService.ModeFast) &&
              ids.Contains(OpenAiOrchestratorService.ModeVision) &&
              ids.Contains("planner") &&
              ids.Contains("reviewer"),
            "BuildModelsPayload missing expected model ids.");

        // 2. Multimodal message parsing & unsafe URL guard
        const string samplePng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        var mmReq = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = "Return strict JSON with action, targetTool, scriptCode, boneMappingSuggestions, comment." },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = "Align skeleton bones" },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = samplePng } }
                    }
                }
            }
        };
        var parsed = OpenAiOrchestratorService.ParseRequestMessages(mmReq);
        Check(parsed.HasImages && parsed.Messages.Count == 1 && parsed.Messages[0].Images?.Count == 1 && parsed.LastUserText == "Align skeleton bones",
            "Multimodal OpenAI message parsing failed.");

        var badImg = false;
        try
        {
            OpenAiOrchestratorService.ParseRequestMessages(new JsonObject
            {
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "file:///C:/Windows/win.ini" } }
                        }
                    }
                }
            });
        }
        catch (WorkflowException) { badImg = true; }
        Check(badImg, "Unsafe non-data image_url was not rejected.");

        // 3. Hub contract preservation (JSON & fenced blocks)
        var jsonContract = OpenAiOrchestratorService.AnalyzeContract(parsed.SystemPrompts, parsed.LastUserText);
        Check(jsonContract.RequiresJson && jsonContract.JsonFields.Contains("scriptCode") && jsonContract.JsonFields.Contains("boneMappingSuggestions"),
            "AnalyzeContract did not detect Hub JSON contract.");
        var cleanedJson = OpenAiOrchestratorService.CleanFinalReply(
            "<think>reasoning</think>\n**Review: PASS.**\n```json\n{\"action\":\"run\",\"targetTool\":\"blender\",\"scriptCode\":\"import bpy\",\"boneMappingSuggestions\":{},\"comment\":\"ok\"}\n```\n",
            jsonContract);
        var parsedCleanJson = JsonNode.Parse(cleanedJson)!;
        Check(parsedCleanJson["action"]?.GetValue<string>() == "run" && parsedCleanJson["targetTool"]?.GetValue<string>() == "blender",
            $"CleanFinalReply broke JSON contract: {cleanedJson}");

        var pymxsContract = OpenAiOrchestratorService.AnalyzeContract(["Respond with a ```pymxs block."], "");
        Check(!pymxsContract.RequiresJson && pymxsContract.RequiredFences.Contains("pymxs"), "AnalyzeContract did not detect pymxs fence.");
        var fencedOut = OpenAiOrchestratorService.CleanFinalReply("**Review: PASS.**\n```pymxs\nfrom pymxs import runtime as rt\n  print rt.selection\n```", pymxsContract);
        Check(fencedOut == "```pymxs\nfrom pymxs import runtime as rt\n  print rt.selection\n```",
            $"CleanFinalReply altered fenced block: {fencedOut}");

        // Exact Hub EvaluateAndGenerateScriptAsync prompt ("pure python code ... without markdown wrappers")
        var hubPipelinePrompt =
            "Respond ONLY with a single valid JSON object matching this exact schema (no markdown fences):\n" +
            "{\n" +
            "  \"action\": \"approve | run_blender_script | run_max_script | pause_for_manual_edit\",\n" +
            "  \"targetTool\": \"Blender | 3dsMax\",\n" +
            "  \"scriptCode\": \"pure python code for bpy or pymxs without markdown wrappers; empty string if action is approve or pause_for_manual_edit\",\n" +
            "  \"boneMappingSuggestions\": { \"sourceBone\": \"targetBone\" },\n" +
            "  \"comment\": \"short explanation in Russian for the WPF log\"\n" +
            "}";
        var hubPipelineContract = OpenAiOrchestratorService.AnalyzeContract([hubPipelinePrompt], "");
        Check(hubPipelineContract.RequiresJson && hubPipelineContract.RequiredFences.Count == 0,
            $"Hub pipeline prompt misclassified: RequiresJson={hubPipelineContract.RequiresJson}, Fences={string.Join(",", hubPipelineContract.RequiredFences)}");

        // Exact Hub ContextLoaderService copilot/agent_tool prompt
        var hubCopilotPrompt =
            "- Blender 4.2-5.x: ```python (bpy + undo_push)\n" +
            "- 3ds Max 2024+: ```pymxs (import pymxs)\n" +
            "- DAZ Studio: ```daz (ES5)\n" +
            "Выводи РОВНО ОДИН блок ```agent_tool за шаг:\n" +
            "```agent_tool\n{\"tool\":\"inspect_scene\"}\n```";
        var hubCopilotContract = OpenAiOrchestratorService.AnalyzeContract([hubCopilotPrompt], "");
        Check(!hubCopilotContract.RequiresJson &&
              hubCopilotContract.RequiredFences.Contains("agent_tool") &&
              hubCopilotContract.RequiredFences.Contains("python"),
            "Hub copilot contract classification failed.");
        var cleanedAgentTool = OpenAiOrchestratorService.CleanFinalReply(
            "<think>check</think>\nСначала проверю сцену:\n```agent_tool\n{\"tool\":\"inspect_scene\"}\n```\nAO_REVIEW_PASS",
            hubCopilotContract);
        Check(cleanedAgentTool.Contains("```agent_tool\n{\"tool\":\"inspect_scene\"}\n```", StringComparison.Ordinal) &&
              !cleanedAgentTool.Contains("AO_REVIEW_PASS", StringComparison.Ordinal),
            $"CleanFinalReply broke agent_tool block: {cleanedAgentTool}");

        // 4. Loopback end-to-end: auto (Planner -> Implementer -> Reviewer PASS & FIX), fast, vision
        var port = AllocateLoopbackPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var receivedModels = new List<string>();
        var sawVisionImage = false;
        var fixRoundRequested = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }

                ctx.Response.ContentType = "application/json";
                if (ctx.Request.Url?.AbsolutePath == "/models")
                {
                    var mb = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"planner-m\",\"context_length\":32768},{\"id\":\"impl-m\",\"context_length\":32768},{\"id\":\"rev-m\",\"context_length\":32768},{\"id\":\"vlm-m\",\"context_length\":32768}]}");
                    ctx.Response.ContentLength64 = mb.Length;
                    await ctx.Response.OutputStream.WriteAsync(mb, cts.Token).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var reqNode = JsonNode.Parse(await reader.ReadToEndAsync(cts.Token).ConfigureAwait(false))!.AsObject();
                var model = reqNode["model"]?.ToString() ?? "";
                receivedModels.Add(model);
                var rawMessages = reqNode["messages"] as JsonArray ?? [];
                var reqParts = new List<string>();
                foreach (var m in rawMessages.OfType<JsonObject>())
                {
                    var (txt, imgs) = OpenAiOrchestratorService.ExtractContentAndImages(m["content"]);
                    reqParts.Add(txt);
                    reqParts.AddRange(imgs);
                }
                var reqText = string.Join("\n", reqParts);
                if (model == "vlm-m" && reqText.Contains(samplePng, StringComparison.Ordinal))
                    sawVisionImage = true;

                string replyText;
                if (model == "planner-m")
                {
                    replyText = "1. Generate rig script\n2. Return strict Hub JSON.";
                }
                else if (model == "impl-m")
                {
                    if (reqText.Contains("```pymxs", StringComparison.Ordinal))
                        replyText = "```pymxs\nfrom pymxs import runtime as rt\nrt.box()\n```";
                    else if (fixRoundRequested && !reqText.Contains("fix comment field", StringComparison.Ordinal))
                        replyText = "{\"action\":\"run\",\"targetTool\":\"blender\",\"scriptCode\":\"import bpy\",\"boneMappingSuggestions\":{},\"comment\":\"draft\"}";
                    else if (fixRoundRequested && reqText.Contains("fix comment field", StringComparison.Ordinal))
                        replyText = "{\"action\":\"run\",\"targetTool\":\"blender\",\"scriptCode\":\"import bpy\",\"boneMappingSuggestions\":{},\"comment\":\"fixed\"}";
                    else
                        replyText = "<think>ok</think>{\"action\":\"run\",\"targetTool\":\"blender\",\"scriptCode\":\"import bpy\",\"boneMappingSuggestions\":{},\"comment\":\"clean\"}";
                }
                else if (model == "rev-m")
                {
                    replyText = fixRoundRequested && !reqText.Contains("\"comment\":\"fixed\"", StringComparison.Ordinal)
                        ? "AO_REVIEW_FIX: fix comment field to 'fixed'"
                        : "AO_REVIEW_PASS";
                }
                else if (model == "vlm-m")
                {
                    replyText = "```python\nimport bpy\nprint('vision ok')\n```";
                }
                else
                {
                    replyText = "ok";
                }

                var payload = new JsonObject
                {
                    ["choices"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["index"] = 0,
                            ["finish_reason"] = "stop",
                            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = replyText }
                        }
                    }
                };
                var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                ctx.Response.Close();
            }
        }, cts.Token);

        try
        {
            var cfg = new JsonObject
            {
                ["roles"] = new JsonObject
                {
                    ["planner"] = new JsonObject { ["base_url"] = $"http://127.0.0.1:{port}", ["api_key"] = "k", ["model"] = "planner-m", ["vision"] = false },
                    ["implementer"] = new JsonObject { ["base_url"] = $"http://127.0.0.1:{port}", ["api_key"] = "k", ["model"] = "impl-m", ["vision"] = false },
                    ["reviewer"] = new JsonObject { ["base_url"] = $"http://127.0.0.1:{port}", ["api_key"] = "k", ["model"] = "rev-m", ["vision"] = false }
                },
                ["custom_workers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "vision-helper",
                        ["title"] = "Vision VLM",
                        ["kind"] = "specialist",
                        ["base_url"] = $"http://127.0.0.1:{port}",
                        ["api_key"] = "k",
                        ["model"] = "vlm-m",
                        ["vision"] = true,
                        ["description"] = "VLM helper",
                        ["system_prompt"] = "Analyze viewport images."
                    }
                }
            };

            // auto PASS path
            var autoRes = OpenAiOrchestratorService.ExecuteChatCompletionAsync(cfg, new JsonObject
            {
                ["model"] = "agent-orchestrator-auto",
                ["temperature"] = 0.1,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "Return strict JSON with action, targetTool, scriptCode, boneMappingSuggestions, comment." },
                    new JsonObject { ["role"] = "user", ["content"] = "Create cube" }
                }
            }, ct: cts.Token).GetAwaiter().GetResult();
            Check(autoRes.RolesExecuted.SequenceEqual(["planner", "implementer", "reviewer"]),
                "Auto pipeline did not execute planner -> implementer -> reviewer.");
            Check(JsonNode.Parse(autoRes.Content)?["comment"]?.GetValue<string>() == "clean",
                $"Auto PASS response unexpected: {autoRes.Content}");

            // auto FIX round path
            fixRoundRequested = true;
            var fixRes = OpenAiOrchestratorService.ExecuteChatCompletionAsync(cfg, new JsonObject
            {
                ["model"] = "agent-orchestrator-auto",
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "Return strict JSON with action, targetTool, scriptCode, boneMappingSuggestions, comment." },
                    new JsonObject { ["role"] = "user", ["content"] = "Create cube" }
                }
            }, ct: cts.Token).GetAwaiter().GetResult();
            Check(fixRes.RolesExecuted.SequenceEqual(["planner", "implementer", "reviewer", "implementer"]),
                "Auto FIX round did not invoke implementer repair pass.");
            Check(JsonNode.Parse(fixRes.Content)?["comment"]?.GetValue<string>() == "fixed",
                $"Auto FIX response unexpected: {fixRes.Content}");
            fixRoundRequested = false;

            // fast path
            var fastRes = OpenAiOrchestratorService.ExecuteChatCompletionAsync(cfg, new JsonObject
            {
                ["model"] = "agent-orchestrator-fast",
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "Return ```pymxs code." },
                    new JsonObject { ["role"] = "user", ["content"] = "Box in 3ds Max" }
                }
            }, ct: cts.Token).GetAwaiter().GetResult();
            Check(fastRes.RolesExecuted.SequenceEqual(["implementer"]) && fastRes.Content.Contains("```pymxs", StringComparison.Ordinal),
                $"Fast path response unexpected: {fastRes.Content}");

            // vision path
            var visionRes = OpenAiOrchestratorService.ExecuteChatCompletionAsync(cfg, new JsonObject
            {
                ["model"] = "agent-orchestrator-vision",
                ["messages"] = mmReq["messages"]!.DeepClone()
            }, ct: cts.Token).GetAwaiter().GetResult();
            Check(visionRes.RolesExecuted.SequenceEqual(["vision-helper"]) && sawVisionImage &&
                  visionRes.Content.Contains("```python", StringComparison.Ordinal),
                $"Vision path failed: roles=[{string.Join(",", visionRes.RolesExecuted)}] sawImg={sawVisionImage} content={visionRes.Content}");

            // auto with attached image (falls back to vision-helper VLM observer -> planner -> implementer -> reviewer)
            sawVisionImage = false;
            var autoMmRes = OpenAiOrchestratorService.ExecuteChatCompletionAsync(cfg, new JsonObject
            {
                ["model"] = "agent-orchestrator-auto",
                ["messages"] = mmReq["messages"]!.DeepClone()
            }, ct: cts.Token).GetAwaiter().GetResult();
            Check(autoMmRes.RolesExecuted.SequenceEqual(["vision-helper", "planner", "implementer", "reviewer"]) && sawVisionImage &&
                  JsonNode.Parse(autoMmRes.Content)?["comment"]?.GetValue<string>() == "clean",
                $"Auto multimodal fallback failed: roles=[{string.Join(",", autoMmRes.RolesExecuted)}] sawImg={sawVisionImage} content={autoMmRes.Content}");

            // 5. VRAM Unload
            var hostUnloaded = false;
            var unloadBytes = OpenAiOrchestratorService.UnloadAllVramAsync(
                NullWorkflowSink.Instance,
                _ => { hostUnloaded = true; return Task.CompletedTask; },
                cts.Token).GetAwaiter().GetResult();
            var unloadNode = JsonNode.Parse(unloadBytes)!;
            Check(hostUnloaded && unloadNode["ok"]?.GetValue<bool>() == true && unloadNode["unloaded"]?.GetValue<bool>() == true,
                "UnloadAllVramAsync failed.");
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); listener.Close(); } catch { }
            try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private static void TestHeavyModelsAndMcp()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }
        static void WriteGguf(string path, string arch, string? genType = null, int? splitCount = null)
        {
            using var bw = new BinaryWriter(File.Create(path), Encoding.UTF8);
            void Str(string s) { var b = Encoding.UTF8.GetBytes(s); bw.Write((ulong)b.Length); bw.Write(b); }
            var kvCount = 1 + (genType is not null ? 1 : 0) + (splitCount is not null ? 1 : 0);
            bw.Write(0x46554747u); // GGUF
            bw.Write(3u);
            bw.Write(0UL);
            bw.Write((ulong)kvCount);
            Str("general.architecture"); bw.Write(8u); Str(arch);
            if (genType is not null) { Str("general.type"); bw.Write(8u); Str(genType); }
            if (splitCount is not null) { Str("split.count"); bw.Write(4u); bw.Write((uint)splitCount.Value); }
        }

        var tmpRoot = Path.Combine(Path.GetTempPath(), $"ao-heavy-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        try
        {
            // 1. Split-shard validation & auxiliary GGUF guard
            var p1 = Path.Combine(tmpRoot, "qwen3-30b-00001-of-00002.gguf");
            var p2 = Path.Combine(tmpRoot, "qwen3-30b-00002-of-00002.gguf");
            var lora = Path.Combine(tmpRoot, "adapter.gguf");
            WriteGguf(p1, "qwen3moe", "model", 2);
            WriteGguf(lora, "llama", "adapter");

            var missingSplitCaught = false;
            try { LlamaManager.ValidateModelFile(p1); }
            catch (WorkflowException) { missingSplitCaught = true; }
            Check(missingSplitCaught, "ValidateModelFile accepted incomplete split GGUF.");

            WriteGguf(p2, "qwen3moe", "model", 2);
            var normalized = LlamaManager.ValidateModelFile(p2);
            Check(string.Equals(normalized, Path.GetFullPath(p1), StringComparison.OrdinalIgnoreCase),
                $"ValidateModelFile did not normalize split shard 2 to shard 1: {normalized}");

            var auxCaught = false;
            try { LlamaManager.ValidateModelFile(lora); }
            catch (WorkflowException) { auxCaught = true; }
            Check(auxCaught, "ValidateModelFile accepted non-model auxiliary GGUF.");

            // 2. Heavy/MoE LlamaArgs + ApplyProcessEnvironment
            var autoLoad = new JsonObject
            {
                ["model_path"] = "qwen/qwen3-moe",
                ["gpu_layers"] = 99,
                ["n_cpu_moe"] = 24,
                ["moe_override_tensor"] = "experts_cpu",
                ["fit_memory"] = "on",
                ["tensor_parallel"] = true,
                ["lora_path"] = lora,
                ["chat_template_override"] = "{{ bos_token }}",
                ["reasoning_budget"] = 1024,
                ["reasoning_budget_message"] = "Answer now.",
                ["gpu_ids"] = new JsonArray(0, 1),
            };
            var args = LlamaManager.LlamaArgs(p1, autoLoad, 18080, NullWorkflowSink.Instance);
            Check(args.Contains("-ot") && args.Contains(".ffn_.*_exps.=CPU"), "LlamaArgs missing -ot MoE CPU offload.");
            Check(args.Contains("--fit") && args.Contains("on"), "LlamaArgs missing --fit on.");
            Check(args.Contains("-sm") && args.Contains("row"), "LlamaArgs missing -sm row.");
            Check(args.Contains("--lora") && args.Contains(lora), "LlamaArgs missing --lora.");
            Check(args.Contains("--chat-template"), "LlamaArgs missing --chat-template.");
            Check(args.Contains("--reasoning-budget-message"), "LlamaArgs missing --reasoning-budget-message.");

            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe");
            LlamaManager.ApplyProcessEnvironment(psi, autoLoad);
            Check(psi.Environment["CUDA_VISIBLE_DEVICES"] == "0,1", "ApplyProcessEnvironment did not set CUDA_VISIBLE_DEVICES.");

            // 3. MCP Schema preservation & name sanitization
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var n1 = Mcp.McpSchemaHelper.SanitizeExposedName("fetch.srv", "get-url", usedNames);
            var n2 = Mcp.McpSchemaHelper.SanitizeExposedName("fetch.srv", "get-url", usedNames);
            Check(n1 == "mcp_fetch_srv_get-url" && n2 == "mcp_fetch_srv_get-url_2", $"SanitizeExposedName mismatch: {n1}, {n2}");

            var longName = Mcp.McpSchemaHelper.SanitizeExposedName(new string('a', 40), new string('b', 40), usedNames);
            Check(longName.Length <= 64, "SanitizeExposedName exceeded 64 chars.");

            var openAiTool = Mcp.McpSchemaHelper.ToOpenAiTool(new Mcp.McpToolInfo(
                "local",
                "search",
                n1,
                "Search things",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["tags"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }
                    }
                }));
            var parameters = openAiTool["function"]!["parameters"]!.AsObject();
            Check(parameters["additionalProperties"] is null && parameters["properties"]?["tags"]?["type"]?.ToString() == "array",
                "ToOpenAiTool altered or stripped schema.");

            // 4. mcp.json validation & LM Studio import + Windows .cmd quoting
            var cmdArgs = Mcp.StdioMcpTransport.BuildCmdArguments(@"C:\Tools\npx.cmd", ["-y", "@mcp/server", "hello world"]);
            Check(cmdArgs.Contains("/d /s /c") && cmdArgs.Contains("\"hello world\""), $"BuildCmdArguments mismatch: {cmdArgs}");

            var targetMcp = Path.Combine(tmpRoot, "mcp.json");
            var lmsMcp = Path.Combine(tmpRoot, "lms_mcp.json");
            File.WriteAllText(lmsMcp, """
                {
                  "mcpServers": {
                    "filesystem": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem", "D:\\work"] },
                    "broken": { "args": ["missing-command"] }
                  }
                }
                """, Encoding.UTF8);
            var imported = Mcp.McpConfigStore.ImportFromLmStudio(out var added, out var updated, out var skipped, lmsMcp, targetMcp);
            Check(added == 1 && updated == 0 && skipped == 1 && imported.McpServers.ContainsKey("filesystem"),
                $"ImportFromLmStudio mismatch: added={added}, updated={updated}, skipped={skipped}");

            // 5. Live loopback Streamable HTTP MCP server (initialize, paginated tools/list, tools/call text & image)
            static int FreePort()
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                var p = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return p;
            }
            var port = FreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var serverTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested && listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                    catch { break; }

                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var raw = await sr.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                    var req = JsonNode.Parse(raw)?.AsObject();
                    var method = req?["method"]?.ToString() ?? "";
                    var idNode = req?["id"]?.DeepClone();

                    if (method == "notifications/initialized")
                    {
                        ctx.Response.StatusCode = 202;
                        ctx.Response.Close();
                        continue;
                    }

                    JsonObject result = method switch
                    {
                        "initialize" => new JsonObject
                        {
                            ["protocolVersion"] = "2024-11-05",
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["serverInfo"] = new JsonObject { ["name"] = "loopback-mcp", ["version"] = "1.0" },
                        },
                        "tools/list" => req?["params"]?["cursor"]?.ToString() == "p2"
                            ? new JsonObject
                            {
                                ["tools"] = new JsonArray(new JsonObject
                                {
                                    ["name"] = "make_img",
                                    ["description"] = "Returns png image",
                                    ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                                }),
                            }
                            : new JsonObject
                            {
                                ["nextCursor"] = "p2",
                                ["tools"] = new JsonArray(new JsonObject
                                {
                                    ["name"] = "echo_item",
                                    ["description"] = "Echoes text",
                                    ["inputSchema"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject { ["msg"] = new JsonObject { ["type"] = "string" } },
                                    },
                                }),
                            },
                        "tools/call" => req?["params"]?["name"]?.ToString() == "make_img"
                            ? new JsonObject
                            {
                                ["content"] = new JsonArray(new JsonObject
                                {
                                    ["type"] = "image",
                                    ["mimeType"] = "image/png",
                                    ["data"] = "AAAA",
                                }),
                            }
                            : new JsonObject
                            {
                                ["content"] = new JsonArray(new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] = "echo:" + (req?["params"]?["arguments"]?["msg"]?.ToString() ?? ""),
                                }),
                            },
                        _ => new JsonObject(),
                    };

                    var payload = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idNode,
                        ["result"] = result,
                    };
                    var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.Headers["Mcp-Session-Id"] = "sess-1";
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            }, cts.Token);

            var liveConfigPath = Path.Combine(tmpRoot, "live_mcp.json");
            File.WriteAllText(liveConfigPath, $$"""
                {
                  "mcpServers": {
                    "live": { "url": "http://127.0.0.1:{{port}}/mcp" },
                    "off_srv": { "url": "http://127.0.0.1:1/off", "disabled": true }
                  }
                }
                """, Encoding.UTF8);

            var mgr = new Mcp.McpManager(liveConfigPath);
            try
            {
                mgr.InitializeAsync(cts.Token).GetAwaiter().GetResult();
                var snaps = mgr.GetSnapshots();
                var liveSnap = snaps.FirstOrDefault(s => s.Id == "live");
                var offSnap = snaps.FirstOrDefault(s => s.Id == "off_srv");
                Check(liveSnap is { State: Mcp.McpServerState.Connected, ToolCount: 2, ServerTitle: "loopback-mcp" },
                    $"Live MCP connect failed: {liveSnap?.State} ({liveSnap?.Error}) tools={liveSnap?.ToolCount}");
                Check(offSnap is { State: Mcp.McpServerState.Disabled }, "Disabled MCP server was not marked Disabled.");

                var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read_file" };
                var (tools, handlers, note) = mgr.BuildToolsetForRequest(new JsonObject(), reserved, NullWorkflowSink.Instance, cts.Token);
                Check(tools.Count == 2 && handlers.ContainsKey("mcp_live_echo_item") && handlers.ContainsKey("mcp_live_make_img"),
                    $"BuildToolsetForRequest tools mismatch: count={tools.Count}");
                Check(note.Contains("mcp_live_echo_item", StringComparison.Ordinal), "BuildToolsetForRequest note missing tool names.");

                var filtered = mgr.BuildToolsetForRequest(new JsonObject { ["mcp_servers"] = new JsonArray("off_srv") }, reserved, NullWorkflowSink.Instance, cts.Token);
                Check(filtered.Tools.Count == 0, "BuildToolsetForRequest injected disabled/unselected server.");

                var echoRes = handlers["mcp_live_echo_item"](new JsonObject { ["msg"] = "hi" }, cts.Token).GetAwaiter().GetResult();
                Check(echoRes.Text == "echo:hi" && echoRes.Images.Count == 0, $"MCP echo call mismatch: {echoRes.Text}");

                var imgRes = handlers["mcp_live_make_img"](new JsonObject(), cts.Token).GetAwaiter().GetResult();
                Check(imgRes.Images.Count == 1 && imgRes.Images[0] == "data:image/png;base64,AAAA", "MCP image call mismatch.");
            }
            finally
            {
                mgr.DisconnectAll();
                cts.Cancel();
                try { listener.Stop(); listener.Close(); } catch { }
                try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch (IOException) { }
        }
    }

    private static void TestWorkingMemoryAndAdaptiveCompaction()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        // 1. Thresholds: 80% for <=32K, 85% above 32K, and custom compact_at override
        Check(ContextAndHistory.CompactLimit(16384, 2048) == (int)(0.80 * 16384), "Default CompactLimit <=32K should be 80%.");
        Check(ContextAndHistory.CompactLimit(65536, 4096) == (int)(0.85 * 65536), "Default CompactLimit >32K should be 85%.");
        Check(ContextAndHistory.CompactLimit(16384, 2048, 0.72) == (int)(0.72 * 16384), "Custom compact_at ratio failed.");

        // 2. Universal tool output cap (including MCP tools) and protected .ao_working_state.md
        Check(CodeTools.ToolProtectedFiles.Contains(WorkflowConstants.WorkingStateFile),
            "Working state file must be protected from direct file-tool overwrites.");
        var hugeMcp = string.Join("\n", Enumerable.Repeat("mcp line payload 0123456789", 400));
        var cappedMcp = CodeTools.CapResult("mcp_fetch_page", hugeMcp, null, 4096);
        Check(cappedMcp.Length < hugeMcp.Length && cappedMcp.Contains("cut at", StringComparison.Ordinal),
            "CapResult did not cap oversized MCP tool output.");

        // 3. State path resolution for workspace vs temp scratch
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"ao-ws-test-{Guid.NewGuid():N}");
        var dataRoot = Path.Combine(tmpRoot, "data");
        var scratchDir = Path.Combine(Path.GetTempPath(), "AgentOrchestrator-chat-abc123");
        var wsWorkspace = Path.Combine(tmpRoot, "real_project");
        Directory.CreateDirectory(wsWorkspace);
        try
        {
            var resolvedWorkspace = WorkingMemoryStore.ResolveStateFilePath(wsWorkspace, "sess-1", dataRoot);
            Check(string.Equals(resolvedWorkspace, Path.Combine(wsWorkspace, ".ao_working_state.md"), StringComparison.OrdinalIgnoreCase),
                $"Workspace working state path mismatch: {resolvedWorkspace}");

            var resolvedScratch = WorkingMemoryStore.ResolveStateFilePath(scratchDir, "sess/1", dataRoot);
            Check(resolvedScratch is not null && resolvedScratch.StartsWith(Path.Combine(dataRoot, "working_state"), StringComparison.OrdinalIgnoreCase),
                $"Scratch working state path mismatch: {resolvedScratch}");

            // 4. Live loopback test: token calibration + pre-compact save_working_state flush + compact + rehydrate + pinned merge
            static int FreePort()
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                var p = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return p;
            }

            var port = FreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var sawFlushToolCall = false;
            var sawSummaryCall = false;
            var resumedRequestText = "";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var serverTask = Task.Run(async () =>
            {
                var chatSeq = 0;
                while (!cts.IsCancellationRequested && listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                    catch { break; }

                    if (ctx.Request.Url?.AbsolutePath == "/models")
                    {
                        var modelsBytes = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"heavy-moe\",\"context_length\":4096}]}");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(modelsBytes, cts.Token).ConfigureAwait(false);
                        ctx.Response.Close();
                        continue;
                    }

                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await sr.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                    var req = JsonNode.Parse(body)!.AsObject();
                    var tools = req["tools"] as JsonArray;
                    var hasFlushTool = tools is { Count: 1 } && tools[0]?["function"]?["name"]?.ToString() == "save_working_state";
                    var sysContent = req["messages"]?[0]?["content"]?.ToString() ?? "";

                    if (hasFlushTool)
                    {
                        sawFlushToolCall = true;
                        var flushResp = new JsonObject
                        {
                            ["choices"] = new JsonArray(new JsonObject
                            {
                                ["finish_reason"] = "tool_calls",
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = "",
                                    ["tool_calls"] = new JsonArray(new JsonObject
                                    {
                                        ["id"] = "ws_1",
                                        ["type"] = "function",
                                        ["function"] = new JsonObject
                                        {
                                            ["name"] = "save_working_state",
                                            ["arguments"] = new JsonObject
                                            {
                                                ["pinned_goal_and_constraints"] = "Keep strict UTF-8 and API v2 compatibility",
                                                ["current_subtask"] = "Refactor parser",
                                                ["files_and_symbols"] = "Parser.cs::ParseHeader",
                                                ["edits_made"] = "Added header offset guard",
                                                ["checks_and_results"] = "Unit test 1 passed",
                                                ["next_step"] = "Update TestParser.cs"
                                            }.ToJsonString()
                                        }
                                    })
                                }
                            }),
                            ["usage"] = new JsonObject { ["prompt_tokens"] = 400, ["completion_tokens"] = 60 }
                        };
                        var b = Encoding.UTF8.GetBytes(flushResp.ToJsonString());
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(b, cts.Token).ConfigureAwait(false);
                        ctx.Response.Close();
                        continue;
                    }

                    if (sysContent.Contains("You compact an AI agent's working history", StringComparison.Ordinal))
                    {
                        sawSummaryCall = true;
                        var sumResp = new JsonObject
                        {
                            ["choices"] = new JsonArray(new JsonObject
                            {
                                ["finish_reason"] = "stop",
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = "Summary of early turns"
                                }
                            }),
                            ["usage"] = new JsonObject { ["prompt_tokens"] = 250, ["completion_tokens"] = 25 }
                        };
                        var b = Encoding.UTF8.GetBytes(sumResp.ToJsonString());
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(b, cts.Token).ConfigureAwait(false);
                        ctx.Response.Close();
                        continue;
                    }

                    chatSeq++;
                    if (chatSeq == 2)
                        resumedRequestText = req["messages"]?.ToJsonString() ?? "";

                    var promptTok = chatSeq == 1 ? 2600 : 1200;
                    var chatResp = new JsonObject
                    {
                        ["choices"] = new JsonArray(new JsonObject
                        {
                            ["finish_reason"] = "stop",
                            ["message"] = new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = $"Turn {chatSeq} ok"
                            }
                        }),
                        ["usage"] = new JsonObject { ["prompt_tokens"] = promptTok, ["completion_tokens"] = 120 }
                    };
                    var cb = Encoding.UTF8.GetBytes(chatResp.ToJsonString());
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(cb, cts.Token).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            }, cts.Token);

            var events = new List<string>();
            var sink = new CallbackWorkflowSink((name, _) => events.Add(name));
            var client = new ApiClient(new RoleEndpointConfig
            {
                BaseUrl = $"http://127.0.0.1:{port}",
                ApiKey = "test-key",
                Model = "heavy-moe",
                Role = "planner",
                Title = "Planner",
                WorkingStatePath = resolvedWorkspace,
            }, sink);

            var sampling = new JsonObject { ["max_tokens"] = 512 };
            var history = new List<EngineMessage>
            {
                new() { Role = "user", Content = "Задача: Keep strict UTF-8 and API v2 compatibility. " + new string('я', 1600) }
            };

            try
            {
                // Turn 1: server reports prompt_tokens=2600 (~800 bytes/tok calibration drops toward ~1.8 chars/tok)
                var r1 = client.CompleteAsync("heavy-moe", history, sampling, eventsEnabled: false, ct: cts.Token).GetAwaiter().GetResult();
                Check(r1.Content == "Turn 1 ok", "Initial turn failed.");
                Check(client.LastPromptTokens == 2600 && client.CalibratedCharsPerToken < 2.8,
                    $"Token calibration did not adapt to dense text: cpt={client.CalibratedCharsPerToken}");

                // Add more turns so calibrated EstimateEffectiveTokens crosses 80% of 4096 (3276)
                history.Add(r1);
                for (var i = 0; i < 4; i++)
                {
                    history.Add(new EngineMessage { Role = "user", Content = $"Шаг {i}: " + new string('б', 500) });
                    history.Add(new EngineMessage { Role = "assistant", Content = $"Ответ {i}: " + new string('в', 500) });
                }
                history.Add(new EngineMessage { Role = "user", Content = "Продолжай работу" });

                var r2 = client.CompleteAsync("heavy-moe", history, sampling, eventsEnabled: false, ct: cts.Token).GetAwaiter().GetResult();
                Check(r2.Content == "Turn 2 ok", "Post-compaction turn failed.");
                Check(sawFlushToolCall, "Pre-compact memory flush did not invoke save_working_state.");
                Check(sawSummaryCall, "Compaction summary step did not run.");
                Check(events.Contains("working_state_saved") && events.Contains("compacted"),
                    $"Missing expected events: {string.Join(",", events)}");
                Check(File.Exists(resolvedWorkspace!), "Working state file was not written to disk.");
                Check(resumedRequestText.Contains("Keep strict UTF-8 and API v2 compatibility", StringComparison.Ordinal)
                      && resumedRequestText.Contains("Update TestParser.cs", StringComparison.Ordinal),
                    "Rehydrated working state was not injected into resumed request.");

                // 5. Verify Pinned section survives a second snapshot update
                WorkingMemoryStore.SaveSnapshot(
                    resolvedWorkspace!,
                    new WorkingStateSnapshot("Now working on TestParser edge cases", "Step 2", "TestParser.cs", "", "", "Run tests"),
                    null,
                    NullWorkflowSink.Instance);
                var diskText = File.ReadAllText(resolvedWorkspace!, Encoding.UTF8);
                Check(diskText.Contains("Keep strict UTF-8 and API v2 compatibility", StringComparison.Ordinal)
                      && diskText.Contains("Now working on TestParser edge cases", StringComparison.Ordinal),
                    "Second working state save lost earlier pinned goal.");
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); listener.Close(); } catch { }
                try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch (IOException) { }
        }
    }

    private static void TestStrataSupport()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        var tmpRoot = Path.Combine(Path.GetTempPath(), $"ao-strata-test-{Guid.NewGuid():N}");
        var bundleDir = Path.Combine(tmpRoot, "qwen4-35b-a3b");
        var tokDir = Path.Combine(bundleDir, "main");
        Directory.CreateDirectory(tokDir);

        try
        {
            var primaryPath = Path.Combine(bundleDir, "Qwen4-35B-A3B-Compact.strata");
            var plePath = Path.Combine(bundleDir, "Qwen4-35B-A3B-PLE-Q4.gguf");
            var mtpPath = Path.Combine(bundleDir, "Qwen4-35B-A3B-MTP.strata");
            var visionPath = Path.Combine(bundleDir, "Qwen4-35B-A3B-Vision.strata");

            File.WriteAllBytes(primaryPath, new byte[64]);
            File.WriteAllText(primaryPath + ".done", "ok", Encoding.UTF8);
            File.WriteAllBytes(plePath, new byte[32]);
            File.WriteAllText(plePath + ".done", "ok", Encoding.UTF8);
            File.WriteAllBytes(mtpPath, new byte[16]);
            File.WriteAllBytes(visionPath, new byte[24]);
            File.WriteAllText(visionPath + ".done", "ok", Encoding.UTF8);

            File.WriteAllText(Path.Combine(tokDir, "tokenizer_config.json"),
                "{\"model_max_length\":262144,\"chat_template\":\"{% if enable_thinking %}<think>{% endif %}\"}",
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(tokDir, "config.json"),
                "{\"max_position_embeddings\":262144,\"architectures\":[\"Qwen4ForCausalLM\"]}",
                Encoding.UTF8);

            var packages = StrataPackageResolver.FindPackages(tmpRoot, includeDefaultStrataDir: false);
            Check(packages.Count == 1, $"Expected 1 strata package, got {packages.Count}");
            var pkg = packages[0];
            Check(pkg.Name == "Qwen4-35B-A3B-Compact", $"Unexpected strata name: {pkg.Name}");
            Check(string.Equals(pkg.PleGgufPath, plePath, StringComparison.OrdinalIgnoreCase), "PLE GGUF sidecar not linked.");
            Check(string.Equals(pkg.MtpPath, mtpPath, StringComparison.OrdinalIgnoreCase), "MTP sidecar not linked.");
            Check(string.Equals(pkg.VisionPath, visionPath, StringComparison.OrdinalIgnoreCase), "Vision sidecar not linked.");
            Check(string.Equals(pkg.TokenizerDir, tokDir, StringComparison.OrdinalIgnoreCase), "Tokenizer dir not linked.");
            Check(pkg.MaxContextLength == 262144, $"Unexpected MaxContextLength: {pkg.MaxContextLength}");
            Check(pkg.SupportsThinking && pkg.SupportsVision && pkg.SupportsMtp, "Expected thinking, vision, and MTP flags.");

            var localGgufs = LauncherLogic.FindLocalGgufs(tmpRoot, Path.Combine(tmpRoot, "no-hub"));
            Check(!localGgufs.Any(g => g.File.Contains("PLE", StringComparison.OrdinalIgnoreCase)),
                "PLE sidecar GGUF should be excluded from standalone GGUF discovery.");

            var autoLoad = new JsonObject
            {
                ["model_path"] = "Qwen4-35B-A3B-Compact",
                ["gguf_file"] = primaryPath,
                ["engine_type"] = "auto",
                ["max_seq_length"] = 32768,
                ["strata_ple_io"] = "direct",
                ["strata_vram_reserve_mib"] = 768,
                ["strata_kv_type"] = "int8",
                ["strata_enable_mtp"] = "on",
                ["strata_enable_vision"] = "on",
            };

            Check(string.Equals(LauncherLogic.ResolveModelFile(autoLoad, tmpRoot, ""), primaryPath, StringComparison.OrdinalIgnoreCase),
                "ResolveModelFile failed to resolve .strata bundle.");
            Check(LauncherLogic.ResolveGguf(autoLoad, tmpRoot, "") is null,
                "ResolveGguf should return null for .strata explicit path.");
            Check(LauncherLogic.IsThinkingModel("Qwen4-35B-A3B-Compact", autoLoad, tmpRoot, ""),
                "IsThinkingModel failed for thinking .strata bundle.");
            Check(LauncherLogic.CanSee(autoLoad, tmpRoot, ""),
                "CanSee should be true when Vision sidecar is present and enabled.");

            var blindLoad = (JsonObject)autoLoad.DeepClone();
            blindLoad["strata_enable_vision"] = "off";
            Check(!LauncherLogic.CanSee(blindLoad, tmpRoot, ""),
                "CanSee should respect strata_enable_vision=off.");

            Check(LlamaManager.ResolveEngineType(autoLoad, primaryPath) == EngineType.Strata,
                "Auto engine resolution failed to detect Strata.");
            var forcedLlama = new JsonObject { ["engine_type"] = "llama_cpp", ["gguf_file"] = primaryPath };
            Check(LlamaManager.ResolveEngineType(forcedLlama, primaryPath) == EngineType.LlamaCpp,
                "Explicit llama_cpp override failed.");
            Check(LlamaManager.ResolveEngineType(new JsonObject { ["engine_type"] = "auto" }, "model.gguf") == EngineType.LlamaCpp,
                "Auto engine resolution failed for GGUF.");
            Check(LlamaManager.ResolveEngineType(new JsonObject { ["engine_type"] = "strata" }, "model.gguf") == EngineType.Strata,
                "Explicit strata override failed.");

            var capsFull = StrataBackend.ParseCapabilities(
                "--model --ple-gguf --ple-io --vram-reserve-mib --kv --max-ctx --mtp --spec --vision --device",
                "strata-q4-lite.exe");
            var argsFull = StrataBackend.BuildEngineArgs(pkg, autoLoad, capsFull, NullWorkflowSink.Instance);
            Check(argsFull.Contains("--model") && argsFull.Contains(primaryPath)
                && argsFull.Contains("--ple-gguf") && argsFull.Contains(plePath)
                && argsFull.Contains("--ple-io") && argsFull.Contains("direct")
                && argsFull.Contains("--max-ctx") && argsFull.Contains("32768")
                && argsFull.Contains("--vram-reserve-mib") && argsFull.Contains("768")
                && argsFull.Contains("--kv") && argsFull.Contains("int8")
                && argsFull.Contains("--mtp") && argsFull.Contains("--spec")
                && argsFull.Contains("--vision"),
                $"Full Strata args missing expected flags: {string.Join(' ', argsFull)}");

            var capsMin = StrataBackend.ParseCapabilities("--native --max-context --vram-reserve", "strata-q4-lite.exe");
            var argsMin = StrataBackend.BuildEngineArgs(pkg, autoLoad, capsMin, NullWorkflowSink.Instance);
            Check(!argsMin.Contains("--model") && !argsMin.Contains("--ple-io") && !argsMin.Contains("--kv")
                && !argsMin.Contains("--mtp") && !argsMin.Contains("--vision")
                && argsMin.Contains("--max-context") && argsMin.Contains("--vram-reserve"),
                $"Minimal capability filtering failed: {string.Join(' ', argsMin)}");

            var cfgNode = JsonNode.Parse(StrataBackend.BuildRuntimeConfigJson(
                @"C:\Strata\strata-q4-lite.exe", pkg, argsFull, autoLoad, Path.Combine(tmpRoot, "strata.log")))!.AsObject();
            Check(cfgNode["arch"]?.ToString() == "qwen4exp_q4_lite"
                && cfgNode["kv"]?.ToString() == "int8"
                && cfgNode["model_name"]?.ToString() == "Qwen4-35B-A3B-Compact"
                && cfgNode["args"] is JsonArray arr && arr.Count == argsFull.Count,
                "BuildRuntimeConfigJson produced unexpected config payload.");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch (IOException) { }
        }
    }
}
