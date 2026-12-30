using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>Handles requests addressed to the in-process ("app") endpoint.</summary>
    internal static class Operations
    {
        public static async Task<JsonNode?> HandleAsync(string op, JsonObject args, CancellationToken ct)
        {
            switch (op)
            {
                case Ops.Ping: return new JsonObject { ["pong"] = true, ["instanceId"] = Agent.InstanceId };
                case Ops.Catalog: return await Task.Run(() => CatalogOp(args)).ConfigureAwait(false);
                case Ops.Instances: return InstancesOp(args);
                case Ops.Invoke: return await InvokeAsync(args, ct).ConfigureAwait(false);
                case Ops.Get: return await GetAsync(args).ConfigureAwait(false);
                case Ops.Set: return await SetAsync(args).ConfigureAwait(false);
                case Ops.Watch: return WatchOp(args);
                case Ops.Configure: return ConfigureOp(args);
                case Ops.Process: return ProcessInfo.Snapshot(args);
                default: throw new RpcException("Unknown operation '" + op + "' for an app endpoint.");
            }
        }

        // ------------------------------------------------------------------------------- catalog

        private static JsonNode CatalogOp(JsonObject args)
        {
            var filter = Json.GetString(args, "filter");
            var values = Json.GetBool(args, "values") ?? true;
            var types = new JsonArray();
            int memberCount = 0;
            using (Tracing.Suppress())
            {
                foreach (var t in Catalog.Types)
                {
                    var members = t.Members.Where(m => Matches(filter, t, m)).ToList();
                    if (members.Count == 0 && !(filter == null || Contains(t.Display, filter) || Contains(t.Description, filter))) continue;
                    var live = t.IsStaticClass ? new List<KeyValuePair<int, object>>() : InstanceRegistry.Of(t.Type);
                    var to = new JsonObject
                    {
                        ["type"] = t.Display,
                        ["fullName"] = t.Type.FullName,
                    };
                    if (t.Description != null) to["description"] = t.Description;
                    if (t.IsStaticClass) to["static"] = true;
                    else if (t.Attributed || t.Members.Any(m => !m.IsStatic))
                    {
                        var inst = new JsonArray();
                        foreach (var kv in live.Take(20)) inst.Add(new JsonObject { ["id"] = kv.Key, ["preview"] = Dumper.Preview(kv.Value, 100) });
                        if (live.Count > 20) inst.Add("…(+" + (live.Count - 20) + ")");
                        to["instances"] = inst;
                    }
                    var ma = new JsonArray();
                    foreach (var m in members)
                    {
                        memberCount++;
                        var mo = new JsonObject
                        {
                            ["id"] = m.Id,
                            ["kind"] = m.Kind.ToString().ToLowerInvariant(),
                            ["signature"] = m.Signature,
                        };
                        if (m.Description != null) mo["description"] = m.Description;
                        if (m.Kind == MemberKind.Method && !m.Woven) mo["traceable"] = false;
                        if ((m.Kind == MemberKind.Field || m.Kind == MemberKind.Property) && !m.CanWrite) mo["readOnly"] = true;
                        if (Listeners.IsOn(m)) mo["listening"] = Listeners.KindText(m);
                        if (values && (m.Kind == MemberKind.Field || m.Kind == MemberKind.Property))
                        {
                            var v = PeekValue(m, live);
                            if (v.Item1) mo["value"] = v.Item2;
                        }
                        ma.Add(mo);
                    }
                    to["members"] = ma;
                    types.Add(to);
                }
            }
            return new JsonObject
            {
                ["target"] = Agent.Config?.Name,
                ["instanceId"] = Agent.InstanceId,
                ["devrpc"] = Agent.Version,
                ["members"] = memberCount,
                ["types"] = types,
            };
        }

        private static bool Matches(string? filter, ExposedType t, ExposedMember m)
            => filter == null || Contains(m.Id, filter) || Contains(m.Description, filter) || Contains(t.Description, filter) || Contains(t.FullDisplay, filter);

        private static bool Contains(string? s, string f) => s != null && s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;

        private static (bool, JsonNode?) PeekValue(ExposedMember m, List<KeyValuePair<int, object>> live)
        {
            object? instance = null;
            if (!m.IsStatic)
            {
                if (live.Count != 1) return (false, null);
                instance = live[0].Value;
            }
            try
            {
                var member = instance != null ? PathResolver.MapToRuntime(m.Member, instance.GetType()) : m.Member;
                var value = Affinity.RunSync(instance, () => member is PropertyInfo p ? p.GetValue(instance, null) : ((FieldInfo)member).GetValue(instance), 1000);
                return (true, Dumper.Dump(value, 1, 10, 200));
            }
            catch (Exception ex)
            {
                var e = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                return (true, "<" + e.GetType().Name + ": " + e.Message + ">");
            }
        }

        private static JsonNode InstancesOp(JsonObject args)
        {
            var typeFilter = Json.GetString(args, "type");
            var arr = new JsonArray();
            using (Tracing.Suppress())
            {
                foreach (var kv in InstanceRegistry.AllLive())
                {
                    var display = Catalog.ForType(kv.Value.GetType())?.Display ?? Dumper.TypeName(kv.Value.GetType());
                    if (typeFilter != null && display.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    arr.Add(new JsonObject { ["id"] = kv.Key, ["type"] = display, ["preview"] = Dumper.Preview(kv.Value, 160) });
                }
            }
            return new JsonObject { ["instances"] = arr };
        }

        // -------------------------------------------------------------------------------- invoke

        private static async Task<JsonNode?> InvokeAsync(JsonObject args, CancellationToken ct)
        {
            var memberText = Json.GetString(args, "member") ?? throw new RpcException("'member' is required.");
            var timeoutMs = Math.Max(100, Math.Min(Json.GetInt(args, "timeoutMs") ?? 30000, 600000));
            var depth = Json.GetInt(args, "depth") ?? 3;
            args.TryGetPropertyValue("args", out var argNode);
            if (argNode is JsonValue av && av.TryGetValue<string>(out var argText))
            {
                // Agents sometimes send the argument object as a JSON string.
                var t = argText.Trim();
                if (t.StartsWith("{", StringComparison.Ordinal) || t.StartsWith("[", StringComparison.Ordinal))
                {
                    try { argNode = JsonNode.Parse(t); } catch { }
                }
            }

            string name = memberText;
            string[]? sigTypes = null;
            var paren = memberText.IndexOf('(');
            if (paren > 0 && memberText.EndsWith(")", StringComparison.Ordinal))
            {
                name = memberText.Substring(0, paren);
                var inner = memberText.Substring(paren + 1, memberText.Length - paren - 2);
                sigTypes = inner.Length == 0 ? new string[0] : inner.Split(',').Select(s => s.Trim()).ToArray();
            }

            var found = Catalog.FindMembers(name);
            var methods = found.Where(m => m.Kind == MemberKind.Method).ToList();
            if (methods.Count == 0)
            {
                if (found.Count > 0)
                    throw new RpcException("'" + found[0].Id + "' is a " + found[0].Kind.ToString().ToLowerInvariant() + "; use get/set" + (found[0].Kind == MemberKind.Event ? "/watch" : "") + " instead.");
                throw new RpcException("No exposed method matches '" + name + "'. Use the catalog to see what is exposed.");
            }
            if (methods.Select(m => m.Owner).Distinct().Count() > 1)
                throw new RpcException("'" + name + "' is ambiguous: " + string.Join(", ", methods.Select(m => m.Id).Distinct()) + ".");

            var method = PickOverload(methods, sigTypes, argNode);
            var mi = method.Method!;
            if (mi.IsGenericMethodDefinition)
                throw new RpcException(method.Id + " is a generic method and cannot be invoked remotely.");

            object? target = null;
            if (!method.IsStatic)
            {
                target = PathResolver.ResolveInstance(method.Owner, Json.GetInt(args, "instance"));
                mi = (MethodInfo)PathResolver.MapToRuntime(mi, target!.GetType());
            }
            else if (mi.DeclaringType != null && mi.DeclaringType.ContainsGenericParameters)
            {
                throw new RpcException(method.Id + " is a static member of an open generic type and cannot be invoked.");
            }

            // Not disposed on purpose: a call that outlives the RPC timeout may still observe the token.
            // CancellationToken parameters are cancelled when the RPC timeout elapses.
            var timeoutCts = new CancellationTokenSource(timeoutMs);
            var values = BindArguments(mi, argNode, timeoutCts.Token);

            var sw = Stopwatch.StartNew();
            int thread = 0;
            var call = Affinity.Run(target, () =>
            {
                thread = Thread.CurrentThread.ManagedThreadId;
                try { return mi.Invoke(target, values); }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw;
                }
            });
            var full = AwaitResultAsync(call, mi.ReturnType);

            var finished = await Task.WhenAny(full, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            var instanceId = target != null ? InstanceRegistry.IdOf(target) : 0;
            var display = method.Id + (instanceId > 0 ? "#" + instanceId : "");
            if (finished != full)
            {
                var callId = Guid.NewGuid().ToString("N").Substring(0, 8);
                _ = full.ContinueWith(t => ReportLateCompletion(display, callId, t, sw, depth), TaskScheduler.Default);
                return new JsonObject
                {
                    ["member"] = display,
                    ["status"] = "running",
                    ["callId"] = callId,
                    ["message"] = "Still running after " + timeoutMs + " ms. The call continues in the app; its completion will appear in the logs (type 'call', callId " + callId + ").",
                };
            }

            var response = new JsonObject { ["member"] = display };
            using (Tracing.Suppress())
            {
                try
                {
                    var (hasResult, result) = await full.ConfigureAwait(false);
                    response["status"] = "completed";
                    if (hasResult) response["result"] = Dumper.Dump(result, depth);
                }
                catch (Exception ex)
                {
                    response["status"] = "threw";
                    response["exception"] = Dumper.Dump(ex, 4);
                }
                var outs = OutValues(mi, values, depth);
                if (outs != null) response["out"] = outs;
            }
            response["durationMs"] = Math.Round((decimal)sw.Elapsed.TotalMilliseconds, 2); // decimal: exact JSON on .NET Framework too
            response["thread"] = thread;
            return response;
        }

        private static void ReportLateCompletion(string display, string callId, Task<(bool, object?)> t, Stopwatch sw, int depth)
        {
            using (Tracing.Suppress())
            {
                string message;
                JsonNode? data;
                string level = Levels.Info;
                if (t.IsFaulted)
                {
                    var ex = t.Exception!.GetBaseException();
                    message = display + " (invoked by agent, call " + callId + ") threw " + ex.GetType().Name + ": " + ex.Message;
                    data = new JsonObject { ["callId"] = callId, ["exception"] = Dumper.Dump(ex, 3) };
                    level = Levels.Error;
                }
                else
                {
                    var (has, result) = t.Result;
                    message = display + " (invoked by agent, call " + callId + ") completed" + (has ? " → " + Dumper.Brief(result) : "");
                    data = new JsonObject { ["callId"] = callId, ["result"] = has ? Dumper.Dump(result, depth) : null };
                }
                message += " [" + (long)sw.Elapsed.TotalMilliseconds + " ms]";
                Agent.Emit(new LogEntry { Type = EntryTypes.Call, Level = level, Source = "rpc", Message = message, Data = data });
            }
        }

        private static async Task<(bool, object?)> AwaitResultAsync(Task<object?> call, Type returnType)
        {
            var value = await call.ConfigureAwait(false);
            if (value is Task task)
            {
                await task.ConfigureAwait(false);
                return ExtractTaskResult(task);
            }
            if (value != null && IsValueTask(value.GetType()))
            {
                var asTask = (Task)value.GetType().GetMethod("AsTask", Type.EmptyTypes)!.Invoke(value, null)!;
                await asTask.ConfigureAwait(false);
                return ExtractTaskResult(asTask);
            }
            return (returnType != typeof(void), value);
        }

        private static bool IsValueTask(Type t)
            => t.FullName == "System.Threading.Tasks.ValueTask" || t.IsGenericType && t.GetGenericTypeDefinition().FullName == "System.Threading.Tasks.ValueTask`1";

        private static (bool, object?) ExtractTaskResult(Task task)
        {
            var t = task.GetType();
            while (t != null && !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))) t = t.BaseType;
            if (t == null || t.GetGenericArguments()[0].Name == "VoidTaskResult") return (false, null);
            return (true, t.GetProperty("Result")!.GetValue(task));
        }

        private static ExposedMember PickOverload(List<ExposedMember> methods, string[]? sigTypes, JsonNode? argNode)
        {
            IEnumerable<ExposedMember> candidates = methods;
            if (sigTypes != null)
            {
                candidates = candidates.Where(m =>
                {
                    var ps = m.Method!.GetParameters();
                    if (ps.Length != sigTypes.Length) return false;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        var pt = ps[i].ParameterType.IsByRef ? ps[i].ParameterType.GetElementType()! : ps[i].ParameterType;
                        if (!string.Equals(Dumper.TypeName(pt), sigTypes[i], StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(pt.Name, sigTypes[i], StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(pt.FullName, sigTypes[i], StringComparison.OrdinalIgnoreCase)) return false;
                    }
                    return true;
                });
            }
            var list = candidates.ToList();
            if (list.Count == 1) return list[0];
            if (list.Count == 0) throw new RpcException("No overload matches. Available: " + string.Join(" | ", methods.Select(m => m.Signature)));

            var fitting = list.Where(m => Fits(m.Method!, argNode)).ToList();
            if (fitting.Count == 1) return fitting[0];
            if (fitting.Count > 1)
            {
                // Prefer the overload that uses every supplied argument with the fewest parameters.
                var exact = fitting.Where(m => BindableCount(m.Method!) == SuppliedCount(argNode)).ToList();
                if (exact.Count == 1) return exact[0];
            }
            throw new RpcException("Ambiguous overloads for " + methods[0].Id + "; specify one as member \"Name(type1,type2)\". Overloads: "
                                   + string.Join(" | ", list.Select(m => m.Signature)));
        }

        private static int SuppliedCount(JsonNode? args) => args is JsonObject o ? o.Count : args is JsonArray a ? a.Count : 0;

        private static int BindableCount(MethodInfo mi) => mi.GetParameters().Count(p => p.ParameterType != typeof(CancellationToken));

        private static bool Fits(MethodInfo mi, JsonNode? args)
        {
            var ps = mi.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).ToArray();
            if (args is JsonObject o)
            {
                foreach (var kv in o)
                    if (!ps.Any(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase))) return false;
                return ps.All(p => p.IsOptional || IsOutOnly(p) || o.Any(kv => string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase)));
            }
            var n = args is JsonArray a ? a.Count : args == null ? 0 : 1;
            var required = ps.Count(p => !p.IsOptional && !IsOutOnly(p));
            return n >= required && n <= ps.Length;
        }

        private static bool IsOutOnly(ParameterInfo p) => p.ParameterType.IsByRef && p.IsOut && !p.IsIn;

        private static object?[] BindArguments(MethodInfo mi, JsonNode? argNode, CancellationToken ct)
        {
            var ps = mi.GetParameters();
            var values = new object?[ps.Length];
            JsonObject? named = argNode as JsonObject;
            List<JsonNode?>? positional = null;
            if (argNode is JsonArray arr) positional = arr.ToList();
            else if (argNode != null && named == null) positional = new List<JsonNode?> { argNode };

            int pos = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var pt = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
                if (pt == typeof(CancellationToken))
                {
                    values[i] = ct;
                    continue;
                }
                JsonNode? node = null;
                bool supplied = false;
                if (named != null)
                {
                    foreach (var kv in named)
                    {
                        if (!string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase)) continue;
                        node = kv.Value;
                        supplied = true;
                        break;
                    }
                }
                else if (positional != null && pos < positional.Count)
                {
                    node = positional[pos++];
                    supplied = true;
                }

                if (supplied) values[i] = ArgBinder.Convert(node, pt, "argument '" + p.Name + "'");
                else if (IsOutOnly(p)) values[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
                else if (p.HasDefaultValue) values[i] = p.DefaultValue is DBNull || p.DefaultValue == null && pt.IsValueType ? (pt.IsValueType ? Activator.CreateInstance(pt) : null) : p.DefaultValue;
                else if (p.IsOptional) values[i] = Type.Missing;
                else if (p.GetCustomAttributes(false).Any(a => a.GetType().Name == "ParamArrayAttribute")) values[i] = Array.CreateInstance(pt.GetElementType()!, 0);
                else throw new RpcException("Missing argument '" + p.Name + "' (" + Dumper.TypeName(pt) + "). Signature: " + Catalog.MethodSignature(mi));
            }
            if (positional != null && pos < positional.Count)
                throw new RpcException("Too many arguments: " + positional.Count + " given. Signature: " + Catalog.MethodSignature(mi));
            return values;
        }

        private static JsonObject? OutValues(MethodInfo mi, object?[] values, int depth)
        {
            JsonObject? o = null;
            var ps = mi.GetParameters();
            for (int i = 0; i < ps.Length; i++)
            {
                if (!ps[i].ParameterType.IsByRef) continue;
                o ??= new JsonObject();
                o[ps[i].Name ?? "arg" + i] = Dumper.Dump(values[i], depth);
            }
            return o;
        }

        // ------------------------------------------------------------------------------- get/set

        private static async Task<JsonNode?> GetAsync(JsonObject args)
        {
            var path = Json.GetString(args, "path") ?? Json.GetString(args, "member") ?? throw new RpcException("'path' is required.");
            var depth = Json.GetInt(args, "depth") ?? 3;
            var instance = Json.GetInt(args, "instance");
            return await Task.Run(() =>
            {
                using (Tracing.Suppress())
                {
                    var slot = PathResolver.Resolve(path, instance);
                    object? value;
                    try { value = Affinity.RunSync(slot.Owner, slot.Get); }
                    catch (TargetInvocationException tie) when (tie.InnerException != null) { throw new RpcException("Reading " + slot.Path + " threw " + tie.InnerException.GetType().Name + ": " + tie.InnerException.Message); }
                    return (JsonNode)new JsonObject
                    {
                        ["path"] = slot.Path,
                        ["type"] = Dumper.TypeName(value?.GetType() ?? slot.ValueType),
                        ["value"] = Dumper.Dump(value, depth),
                    };
                }
            }).ConfigureAwait(false);
        }

        private static async Task<JsonNode?> SetAsync(JsonObject args)
        {
            var path = Json.GetString(args, "path") ?? Json.GetString(args, "member") ?? throw new RpcException("'path' is required.");
            if (!args.TryGetPropertyValue("value", out var valueNode)) throw new RpcException("'value' is required (use null to clear).");
            var instance = Json.GetInt(args, "instance");
            return await Task.Run(() =>
            {
                using (Tracing.Suppress())
                {
                    var slot = PathResolver.Resolve(path, instance);
                    if (slot.Setter == null) throw new RpcException(slot.Path + " cannot be written" + (slot.ReadOnlyReason != null ? ": " + slot.ReadOnlyReason : "."));
                    var newValue = ArgBinder.Convert(valueNode, slot.ValueType, "value for " + slot.Path);
                    object? old = null;
                    try { old = Affinity.RunSync(slot.Owner, slot.Get); } catch { }
                    var oldDump = Dumper.Dump(old, 2);
                    try { Affinity.RunSync(slot.Owner, () => { slot.Set(newValue); return null; }); }
                    catch (TargetInvocationException tie) when (tie.InnerException != null)
                    {
                        throw new RpcException("Setting " + slot.Path + " threw " + tie.InnerException.GetType().Name + ": " + tie.InnerException.Message);
                    }
                    object? now = null;
                    try { now = Affinity.RunSync(slot.Owner, slot.Get); } catch { }
                    return (JsonNode)new JsonObject
                    {
                        ["path"] = slot.Path,
                        ["old"] = oldDump,
                        ["new"] = Dumper.Dump(now, 2),
                    };
                }
            }).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------------- watch/configure

        private static JsonNode WatchOp(JsonObject args)
        {
            var member = Json.GetString(args, "member");
            if (string.IsNullOrWhiteSpace(member)) return new JsonObject { ["active"] = Listeners.List() };
            var on = Json.GetBool(args, "on") ?? true;
            var interval = Json.GetInt(args, "intervalMs");
            var found = Catalog.FindMembers(member!);
            if (found.Count == 0) throw new RpcException("No exposed member matches '" + member + "'.");
            if (found.Select(m => m.Owner).Distinct().Count() > 1)
                throw new RpcException("'" + member + "' is ambiguous: " + string.Join(", ", found.Select(m => m.Id).Distinct()) + ".");
            var results = new JsonArray();
            foreach (var m in found) results.Add(Listeners.Set(m, on, interval));
            return new JsonObject { ["changed"] = results, ["active"] = Listeners.List() };
        }

        private static JsonNode ConfigureOp(JsonObject args)
        {
            var minLevel = Json.GetString(args, "minLevel");
            if (minLevel != null) CaptureSettings.MinLevel = Levels.Normalize(minLevel);
            var console = Json.GetBool(args, "console");
            if (console.HasValue)
            {
                if (console.Value && Agent.Config?.Hosted == true)
                    throw new RpcException("Console output is captured by devrpc-host for hosted apps (source stdout/stderr); in-process console capture stays off.");
                CaptureSettings.Console = console.Value;
                if (console.Value) ConsoleCapture.Install();
            }
            var ilogger = Json.GetBool(args, "ilogger");
            if (ilogger.HasValue) CaptureSettings.ILogger = ilogger.Value;
            var iloggerLevel = Json.GetString(args, "iloggerLevel");
            if (iloggerLevel != null)
            {
                CaptureSettings.ILoggerLevel = Levels.Normalize(iloggerLevel);
                LoggingEventListener.Reconfigure();
            }
            var trace = Json.GetBool(args, "trace");
            if (trace.HasValue) CaptureSettings.Trace = trace.Value;
            var firstChance = Json.GetBool(args, "firstChance");
            if (firstChance.HasValue) CaptureSettings.FirstChance = firstChance.Value;
            var slow = Json.GetInt(args, "slowCallMs");
            if (slow.HasValue) Tracing.SlowCallMs = Math.Max(50, slow.Value);
            var o = CaptureSettings.ToJson();
            o["slowCallMs"] = Tracing.SlowCallMs;
            o["hosted"] = Agent.Config?.Hosted ?? false;
            return o;
        }
    }
}
