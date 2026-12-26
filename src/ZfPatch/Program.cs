using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace ZfPatch
{
    static class Program
    {
        static bool HasRuCall(MethodDef method, string name)
        {
            foreach (var ins in method.Body.Instructions)
                if (ins.OpCode == OpCodes.Call && ins.Operand is IMethod im &&
                    im.DeclaringType != null && im.DeclaringType.Name == "RuText" && im.Name == name)
                    return true;
            return false;
        }


        static bool IsCallTo(Instruction ins, string typeFull, string name)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) return false;
            var im = ins.Operand as IMethod;
            return im != null && im.Name == name && im.DeclaringType != null &&
                   (typeFull == null || im.DeclaringType.FullName == typeFull);
        }

        static bool IsFieldLoad(Instruction ins, string typeFull, params string[] fields)
        {
            if (ins.OpCode != OpCodes.Ldfld) return false;
            var f = ins.Operand as IField;
            if (f == null || f.DeclaringType == null || f.DeclaringType.FullName != typeFull) return false;
            for (int i = 0; i < fields.Length; i++)
                if (f.Name == fields[i]) return true;
            return false;
        }

        static bool HasConvertAfter(IList<Instruction> ins, int index, IMethod convert)
        {
            if (index + 1 >= ins.Count) return false;
            var next = ins[index + 1];
            return (next.OpCode == OpCodes.Call || next.OpCode == OpCodes.Callvirt) &&
                   next.Operand is IMethod im && im.Name == convert.Name &&
                   im.DeclaringType != null && im.DeclaringType.FullName == convert.DeclaringType.FullName;
        }

        static int WrapFieldsAll(MethodDef method, string typeFull, IMethod convert, params string[] fields)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            int n = 0;
            for (int i = ins.Count - 1; i >= 0; i--)
            {
                if (!IsFieldLoad(ins[i], typeFull, fields)) continue;
                if (HasConvertAfter(ins, i, convert)) continue;
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, convert));
                n++;
            }
            return n;
        }

        static int WrapFieldsBefore(MethodDef method, string typeFull, IMethod convert,
            Func<Instruction, bool> isTarget, int window, params string[] fields)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            var positions = new SortedSet<int>();
            for (int i = 0; i < ins.Count; i++)
            {
                if (!isTarget(ins[i])) continue;
                for (int j = Math.Max(0, i - window); j < i; j++)
                    if (IsFieldLoad(ins[j], typeFull, fields) && !HasConvertAfter(ins, j, convert))
                        positions.Add(j);
            }
            foreach (int i in positions.Reverse())
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, convert));
            return positions.Count;
        }

        static HashSet<Instruction> BackdropResizeDimensionGetters(MethodDef method)
        {
            var skip = new HashSet<Instruction>();
            if (!method.HasBody) return skip;
            var ins = method.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "CoOpSpRpG.ScrollingBackdrop", "resize")) continue;
                int found = 0;
                for (int j = i - 1; j >= 0 && j >= i - 30 && found < 2; j--)
                {
                    var im = ins[j].Operand as IMethod;
                    if ((ins[j].OpCode == OpCodes.Callvirt || ins[j].OpCode == OpCodes.Call) &&
                        im != null && im.DeclaringType != null &&
                        im.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.Viewport" &&
                        (im.Name == "get_Width" || im.Name == "get_Height"))
                    {
                        skip.Add(ins[j]);
                        found++;
                    }
                }
            }
            return skip;
        }

        static int WrapViewportDimensions(MethodDef method, IMethod convert)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            var skip = BackdropResizeDimensionGetters(method);
            int n = 0;
            for (int i = ins.Count - 1; i >= 0; i--)
            {
                var im = ins[i].Operand as IMethod;
                if ((ins[i].OpCode != OpCodes.Callvirt && ins[i].OpCode != OpCodes.Call) || im == null ||
                    im.DeclaringType == null || im.DeclaringType.FullName != "Microsoft.Xna.Framework.Graphics.Viewport" ||
                    (im.Name != "get_Width" && im.Name != "get_Height")) continue;
                if (skip.Contains(ins[i])) continue;
                if (HasConvertAfter(ins, i, convert)) continue;
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, convert));
                n++;
            }
            return n;
        }

        static int PatchMouseGetState(MethodDef method, IMethod scaledGetter)
        {
            if (!method.HasBody) return 0;
            int n = 0;
            foreach (var ins in method.Body.Instructions)
            {
                if (!IsCallTo(ins, "Microsoft.Xna.Framework.Input.Mouse", "GetState")) continue;
                ins.Operand = scaledGetter;
                ins.OpCode = OpCodes.Call;
                n++;
            }
            return n;
        }

        static int PatchHudMouseArgument(MethodDef method, IMethod hudRect)
        {
            if (!method.HasBody) return 0;
            Parameter target = null;
            foreach (var p in method.Parameters)
                if (p.Type.FullName == "Microsoft.Xna.Framework.Rectangle") { target = p; break; }
            if (target == null) return 0;
            var ins = method.Body.Instructions;
            ins.Insert(0, Instruction.Create(OpCodes.Call, hudRect));
            ins.Insert(0, Instruction.Create(OpCodes.Ldarga, target));
            method.Body.MaxStack = Math.Max(method.Body.MaxStack, (ushort)4);
            return 1;
        }

        static Instruction FindNullGuardStart(IList<Instruction> ins, Instruction call)
        {
            int c = ins.IndexOf(call);
            for (int i = c - 1; i >= 0 && i >= c - 14; i--)
            {
                if ((ins[i].OpCode != OpCodes.Brfalse && ins[i].OpCode != OpCodes.Brfalse_S) ||
                    !(ins[i].Operand is Instruction target)) continue;
                int ti = ins.IndexOf(target);
                if (ti <= c || ti > c + 8) continue;
                for (int j = i - 1; j >= 0 && j >= i - 8; j--)
                    if (ins[j].OpCode == OpCodes.Ldsfld) return ins[j];
            }
            return null;
        }

        static Instruction FindNullGuardTarget(IList<Instruction> ins, Instruction call)
        {
            int c = ins.IndexOf(call);
            for (int i = c - 1; i >= 0 && i >= c - 14; i--)
            {
                if ((ins[i].OpCode != OpCodes.Brfalse && ins[i].OpCode != OpCodes.Brfalse_S) ||
                    !(ins[i].Operand is Instruction target)) continue;
                int ti = ins.IndexOf(target);
                if (ti > c && ti <= c + 8) return target;
            }
            return null;
        }

        static Instruction FindOuterBranchTargetAfter(IList<Instruction> ins, Instruction anchor, Instruction lastCall)
        {
            int a = ins.IndexOf(anchor), last = ins.IndexOf(lastCall);
            for (int i = a + 1; i < last; i++)
            {
                if ((ins[i].OpCode != OpCodes.Brfalse && ins[i].OpCode != OpCodes.Brfalse_S) ||
                    !(ins[i].Operand is Instruction target)) continue;
                if (ins.IndexOf(target) > last) return target;
            }
            return null;
        }

        static void InsertWidgetSplit(MethodDef method, Instruction firstCall, Instruction lastCall, IMethod suspend, IMethod resume)
        {
            var ins = method.Body.Instructions;
            Instruction firstGuard = FindNullGuardStart(ins, firstCall) ?? firstCall;
            Instruction lastTarget = FindNullGuardTarget(ins, lastCall);
            int resumeAt = lastTarget != null ? ins.IndexOf(lastTarget) + 1 : ins.IndexOf(lastCall) + 1;
            ins.Insert(resumeAt, Instruction.Create(OpCodes.Call, resume));
            ins.Insert(ins.IndexOf(firstGuard), Instruction.Create(OpCodes.Call, suspend));
        }

        static int PatchTooltipPositions(MethodDef method, IMethod scaleVector)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            var calls = new List<Instruction>();
            foreach (var insn in ins)
                if (IsCallTo(insn, "CoOpSpRpG.ToolTip", "set_position")) calls.Add(insn);
            foreach (var call in calls) ins.Insert(ins.IndexOf(call), Instruction.Create(OpCodes.Call, scaleVector));
            if (calls.Count > 0) method.Body.MaxStack = Math.Max(method.Body.MaxStack, (ushort)4);
            return calls.Count;
        }

        static int PatchInventoryHudGuard(MethodDef method, IMethod predicate)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "System.Type", "op_Equality")) continue;
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, predicate));
                method.Body.MaxStack = Math.Max(method.Body.MaxStack, (ushort)4);
                return 1;
            }
            return 0;
        }

        static int ScaleLocalRectangleCtors(MethodDef method, IMethod scalePoint)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            int n = 0;
            for (int i = ins.Count - 1; i >= 0; i--)
            {
                if (ins[i].OpCode != OpCodes.Call || !IsCallTo(ins[i], "Microsoft.Xna.Framework.Rectangle", ".ctor")) continue;
                if (i < 7) continue;
                var addr = ins[i - 7];
                if (addr.OpCode != OpCodes.Ldloca && addr.OpCode != OpCodes.Ldloca_S) continue;
                var local = addr.Operand as Local;
                if (local == null) continue;
                // Value-type constructors called on a local address: scale that local once right after
                // it is built, before any UI hit-test code reuses it.
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, scalePoint));
                ins.Insert(i + 1, Instruction.Create(OpCodes.Ldloca, local));
                n++;
            }
            return n;
        }

        static (int patched, int total) PatchBeginCallsMap(MethodDef method, Dictionary<int, IMethod> wanted)
        {
            int total = 0, patched = 0;
            if (!method.HasBody) return (0, 0);
            foreach (var ins in method.Body.Instructions)
            {
                if (!IsCallTo(ins, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "Begin")) continue;
                IMethod repl;
                if (wanted.TryGetValue(total, out repl))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = repl;
                    patched++;
                }
                total++;
            }
            return (patched, total);
        }

        /// <summary>Counts every Begin in the method (the game's SpriteBatch.Begin and the RuUi
        /// replacements already inserted by this mode) so indexes stay the original 0-based order, and
        /// redirects the wanted ones to a crisp-sampler Begin.</summary>
        static (int patched, int total) PatchUiBeginCallsMap(MethodDef method, IMethod crispBegin, int[] wanted)
        {
            var want = new HashSet<int>(wanted);
            int total = 0, patched = 0;
            if (!method.HasBody) return (0, 0);
            foreach (var ins in method.Body.Instructions)
            {
                bool isBegin = IsCallTo(ins, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "Begin")
                    || IsCallTo(ins, "RuHook.RuUi", "BeginScaled")
                    || IsCallTo(ins, "RuHook.RuUi", "BeginObserved")
                    || IsCallTo(ins, "RuHook.RuUi", "BeginCrisp");
                if (!isBegin) continue;
                if (want.Contains(total))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = crispBegin;
                    patched++;
                }
                total++;
            }
            return (patched, total);
        }

        static (int patched, int total) PatchBatchEndCallsAt(MethodDef method, IMethod endBatch, int[] indexes)
        {
            var wanted = new HashSet<int>(indexes);
            int total = 0, patched = 0;
            if (!method.HasBody) return (0, 0);
            foreach (var ins in method.Body.Instructions)
            {
                if (!IsCallTo(ins, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "End")) continue;
                if (wanted.Contains(total))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = endBatch;
                    patched++;
                }
                total++;
            }
            return (patched, total);
        }

        static int WrapViewportBefore(MethodDef method, IMethod convert,
            Func<IList<Instruction>, int, bool> isTargetAt, int window)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            var positions = new SortedSet<int>();
            for (int i = 0; i < ins.Count; i++)
            {
                if (!isTargetAt(ins, i)) continue;
                for (int j = Math.Max(0, i - window); j < i; j++)
                {
                    var im = ins[j].Operand as IMethod;
                    if ((ins[j].OpCode != OpCodes.Call && ins[j].OpCode != OpCodes.Callvirt) || im == null ||
                        im.DeclaringType == null || im.DeclaringType.FullName != "Microsoft.Xna.Framework.Graphics.Viewport" ||
                        (im.Name != "get_Width" && im.Name != "get_Height")) continue;
                    if (!HasConvertAfter(ins, j, convert)) positions.Add(j);
                }
            }
            foreach (int i in positions.Reverse())
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, convert));
            return positions.Count;
        }

        static bool IsLoadLocal(MethodDef method, Instruction ins, Local local)
        {
            if (ins.Operand == local && (ins.OpCode == OpCodes.Ldloc || ins.OpCode == OpCodes.Ldloc_S)) return true;
            int idx = -1;
            for (int k = 0; k < method.Body.Variables.Count; k++)
                if (method.Body.Variables[k] == local) { idx = k; break; }
            if (idx == 0) return ins.OpCode == OpCodes.Ldloc_0;
            if (idx == 1) return ins.OpCode == OpCodes.Ldloc_1;
            if (idx == 2) return ins.OpCode == OpCodes.Ldloc_2;
            if (idx == 3) return ins.OpCode == OpCodes.Ldloc_3;
            return false;
        }

        static int InsertLogicalClickRect(MethodDef method, IMethod copyScaled, out Local logicalRect)
        {
            logicalRect = null;
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            Local click = null;
            int ctorIdx = -1;
            for (int i = 7; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "Microsoft.Xna.Framework.Rectangle", ".ctor")) continue;
                if (!IsCallTo(ins[i - 3], "Microsoft.Xna.Framework.Input.MouseState", "get_Y") ||
                    !IsCallTo(ins[i - 5], "Microsoft.Xna.Framework.Input.MouseState", "get_X")) continue;
                var locIns = ins[i - 7];
                if ((locIns.OpCode == OpCodes.Ldloca || locIns.OpCode == OpCodes.Ldloca_S) && locIns.Operand is Local l)
                {
                    click = l;
                    ctorIdx = i;
                    break;
                }
            }
            if (click == null) return 0;
            logicalRect = new Local(click.Type);
            method.Body.Variables.Add(logicalRect);
            ins.Insert(ctorIdx + 1, Instruction.Create(OpCodes.Call, copyScaled));
            ins.Insert(ctorIdx + 1, Instruction.Create(OpCodes.Ldloca, logicalRect));
            ins.Insert(ctorIdx + 1, Instruction.Create(OpCodes.Ldloca, click));
            int replaced = 0;
            for (int i = 0; i < ins.Count; i++)
            {
                if (!IsLoadLocal(method, ins[i], click)) continue;
                int j = i + 1;
                while (j < ins.Count && ins[j].OpCode == OpCodes.Nop) j++;
                if (j >= ins.Count) continue;
                if (!IsCallTo(ins[j], "CoOpSpRpG.Clickable", "hover") &&
                    !IsCallTo(ins[j], "CoOpSpRpG.LogisticsScreenRev3", "updateButtons")) continue;
                ins[i].OpCode = OpCodes.Ldloc;
                ins[i].Operand = logicalRect;
                replaced++;
            }
            method.Body.MaxStack = Math.Max(method.Body.MaxStack, (ushort)8);
            return replaced;
        }

        static int PatchReturnCalls(MethodDef method, IMethod call)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            int n = 0;
            for (int i = ins.Count - 1; i >= 0; i--)
            {
                if (ins[i].OpCode != OpCodes.Ret) continue;
                var ret = ins[i];
                var refresh = Instruction.Create(OpCodes.Call, call);
                ins.Insert(i, refresh);
                // If a finally/filter handler ends at the return, inserting before it would put
                // the call inside the handler and make the method invalid IL. Keep the call outside.
                foreach (var eh in method.Body.ExceptionHandlers)
                {
                    if (eh.TryStart == ret) eh.TryStart = refresh;
                    if (eh.TryEnd == ret) eh.TryEnd = refresh;
                    if (eh.HandlerStart == ret) eh.HandlerStart = refresh;
                    if (eh.HandlerEnd == ret) eh.HandlerEnd = refresh;
                    if (eh.FilterStart == ret) eh.FilterStart = refresh;
                }
                // Branches that jumped straight to the old return must execute the inserted call too.
                foreach (var br in ins)
                {
                    if (br == refresh) continue;
                    if (br.Operand == ret && (br.OpCode.OperandType == OperandType.InlineBrTarget || br.OpCode.OperandType == OperandType.ShortInlineBrTarget || br.OpCode.OperandType == OperandType.InlineSwitch))
                        br.Operand = refresh;
                    else if (br.OpCode.OperandType == OperandType.InlineSwitch && br.Operand is IList<Instruction> targets)
                    {
                        for (int ti = 0; ti < targets.Count; ti++)
                            if (targets[ti] == ret) targets[ti] = refresh;
                    }
                }
                n++;
            }
            return n;
        }

        static int PatchConfigUiScale(MethodDef method, IMethod replacement)
        {
            if (!method.HasBody) return 0;
            int n = 0;
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Ldsfld) continue;
                var f = ins.Operand as IField;
                if (f == null || f.DeclaringType == null || f.DeclaringType.FullName != "CoOpSpRpG.CONFIG" || f.Name != "uiScale") continue;
                ins.OpCode = OpCodes.Call;
                ins.Operand = replacement;
                n++;
            }
            return n;
        }

        static (int patched, int total) PatchBeginCalls(MethodDef method, IMethod scaledBegin, int[] wanted)
        {
            int total = 0, patched = 0;
            if (!method.HasBody) return (0, 0);
            foreach (var ins in method.Body.Instructions)
            {
                if (!IsCallTo(ins, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "Begin")) continue;
                if (wanted == null || wanted.Contains(total))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = scaledBegin;
                    patched++;
                }
                total++;
            }
            return (patched, total);
        }

        static void RaiseStack(MethodDef method, int minimum)
        {
            if (method.HasBody && method.Body.MaxStack < minimum) method.Body.MaxStack = (ushort)minimum;
        }

        static int PatchRectangleMouseHotspots(MethodDef method, IMethod scalePoint)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            int n = 0;
            // rectangle.X/Y = currentMouse.X/Y  (after currentMouse = Mouse.GetState in ShipDesign.updateInput)
            for (int i = 1; i < ins.Count; i++)
            {
                var f = ins[i].Operand as IField;
                if (ins[i].OpCode != OpCodes.Stfld || f == null || f.Name != "Y" ||
                    f.DeclaringType == null || f.DeclaringType.FullName != "Microsoft.Xna.Framework.Rectangle") continue;
                if (!IsCallTo(ins[i - 1], "Microsoft.Xna.Framework.Input.MouseState", "get_Y")) continue;
                Local local = null;
                for (int k = i - 1; k >= Math.Max(0, i - 7); k--)
                {
                    if ((ins[k].OpCode == OpCodes.Ldloca || ins[k].OpCode == OpCodes.Ldloca_S) && ins[k].Operand is Local l)
                    {
                        local = l;
                        break;
                    }
                }
                if (local == null) continue;
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, scalePoint));
                ins.Insert(i + 1, Instruction.Create(OpCodes.Ldloca, local));
                n++;
                break;
            }
            // Rectangle rectangle2 = new Rectangle(mState.X, mState.Y, 1, 1);
            for (int i = 7; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "Microsoft.Xna.Framework.Rectangle", ".ctor")) continue;
                if (!IsCallTo(ins[i - 3], "Microsoft.Xna.Framework.Input.MouseState", "get_Y") ||
                    !IsCallTo(ins[i - 5], "Microsoft.Xna.Framework.Input.MouseState", "get_X")) continue;
                var locIns = ins[i - 7];
                if ((locIns.OpCode != OpCodes.Ldloca && locIns.OpCode != OpCodes.Ldloca_S) || !(locIns.Operand is Local local)) continue;
                ins.Insert(i + 1, Instruction.Create(OpCodes.Call, scalePoint));
                ins.Insert(i + 1, Instruction.Create(OpCodes.Ldloca, local));
                n++;
                break;
            }
            return n;
        }



        static int PatchBatchEndCalls(MethodDef method, IMethod endBatch)
        {
            if (!method.HasBody) return 0;
            int n = 0;
            foreach (var ins in method.Body.Instructions)
            {
                if (!IsCallTo(ins, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "End")) continue;
                ins.OpCode = OpCodes.Call;
                ins.Operand = endBatch;
                n++;
            }
            return n;
        }

        static int PatchScrollCanvasScissor(MethodDef method, IMethod scaleScissor)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            for (int i = 2; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "Microsoft.Xna.Framework.Graphics.GraphicsDevice", "set_ScissorRectangle")) continue;
                if (!IsFieldLoad(ins[i - 1], "CoOpSpRpG.GuiElement", "region")) continue;
                ins.Insert(i, Instruction.Create(OpCodes.Call, scaleScissor));
                return 1;
            }
            return 0;
        }

        static int PatchStatsMenuMouseGuard(MethodDef method, IMethod convert)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (!IsCallTo(ins[i], "Microsoft.Xna.Framework.Rectangle", "Contains")) continue;
                if (i < 7) continue;
                if (!IsCallTo(ins[i - 1], "Microsoft.Xna.Framework.Input.MouseState", "get_Y") ||
                    !IsCallTo(ins[i - 4], "Microsoft.Xna.Framework.Input.MouseState", "get_X")) continue;
                // Only the stats-panel hover guard feeds physical currentMouse.X/Y into a logical
                // GuiElement.region; the rest of updateInput stays in physical world coordinates.
                ins.Insert(i, Instruction.Create(OpCodes.Call, convert));
                ins.Insert(i - 3, Instruction.Create(OpCodes.Call, convert));
                return 1;
            }
            return 0;
        }

        static int InjectCursorBatchSplit(MethodDef method, IMethod split)
        {
            if (!method.HasBody) return 0;
            var ins = method.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                var f = ins[i].Operand as IField;
                if (ins[i].OpCode != OpCodes.Ldsfld || f == null || f.Name != "hardwareCursor") continue;
                if (ins[i].OpCode == OpCodes.Ldsfld && f.DeclaringType != null && f.DeclaringType.Name != "CONFIG") continue;
                ins.Insert(i, Instruction.Create(OpCodes.Call, split));
                ins.Insert(i, Instruction.Create(OpCodes.Ldarg_2));
                return 1;
            }
            return 0;
        }

        static int Main(string[] args)
        {
            if (args.Length < 2) { Console.WriteLine("usage: info <dll> | hook <target.dll> <hook.dll> <out.dll>"); return 1; }
            if (args[0] == "info")
            {
                using var mod = ModuleDefMD.Load(args[1]);
                var asm = mod.Assembly;
                Console.WriteLine($"name={asm?.Name} version={asm?.Version} signed={asm?.HasPublicKey} token={(asm?.PublicKeyToken?.ToString() ?? "-")}");
                foreach (var t in mod.GetTypes())
                    foreach (var m in t.Methods)
                        if ((m.Name == "DrawString" || m.Name == "MeasureString") && m.HasBody)
                            Console.WriteLine($"  {t.FullName}::{m.Name}({string.Join(", ", m.Parameters.Select(p => p.Type.TypeName))})");
                return 0;
            }
            if (args[0] == "methods")
            {
                using var mod = ModuleDefMD.Load(args[1]);
                string filter = args.Length > 2 ? args[2] : "";
                foreach (var t in mod.GetTypes())
                    foreach (var m in t.Methods)
                        if (m.Name.Contains(filter) && m.HasBody)
                            Console.WriteLine($"{t.FullName}::{m.Name}({string.Join(", ", m.Parameters.Select(p2 => p2.Type.FullName))})");
                return 0;
            }
            if (args[0] == "hookwhere")
            {
                string target = args[1], hookDll = args[2], output = args[3], typeFilter = args[4];
                int patched2 = 0;
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    var ruType = hookMod.Find("RuHook.RuText", false) ?? throw new Exception("RuHook.RuText not found");
                    var tMethod = ruType.FindMethod("T");
                    var fixMethod = ruType.FindMethod("Fix");
                    var importer = new Importer(mod);
                    var tRef = (IMethod)importer.Import(tMethod);
                    IMethod fixRef = fixMethod != null ? (IMethod)importer.Import(fixMethod) : null;
                    foreach (var type in mod.GetTypes())
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            string full = type.FullName + "::" + method.Name;
                            if (!full.StartsWith(typeFilter, StringComparison.Ordinal)) continue;
                            int textIdx = -1;
                            for (int i = 0; i < method.Parameters.Count; i++)
                                if (method.Parameters[i].Type.FullName == "System.String") { textIdx = i; break; }
                            if (textIdx < 0) continue;
                            var body = method.Body;
                            var instrs = body.Instructions;
                            if (HasRuCall(method, "T")) continue;
                            int fontIdx = -1;
                            if (fixRef != null)
                                for (int i = 0; i < method.Parameters.Count; i++)
                                    if (method.Parameters[i].Type.FullName == "Microsoft.Xna.Framework.Graphics.SpriteFont") { fontIdx = i; break; }
                            if (fontIdx >= 0)
                            {
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Starg, method.Parameters[textIdx]));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Call, fixRef));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[textIdx]));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[fontIdx]));
                            }
                            body.Instructions.Insert(0, Instruction.Create(OpCodes.Starg, method.Parameters[textIdx]));
                            body.Instructions.Insert(0, Instruction.Create(OpCodes.Call, tRef));
                            body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[textIdx]));
                            if (method.Body.MaxStack < 8) method.Body.MaxStack = 8;
                            patched2++;
                            Console.WriteLine("patched " + full + " arg" + textIdx + (fontIdx >= 0 ? " +fontfix" : ""));
                        }
                    mod.Write(output);
                }
                Console.WriteLine($"done, {patched2} methods patched");
                return patched2 > 0 ? 0 : 1;
            }
            if (args[0] == "typestring")
            {
                string filter = args.Length > 2 ? args[2] : "";
                using (var mod = ModuleDefMD.Load(args[1]))
                    foreach (var type in mod.GetTypes())
                    {
                        if (filter.Length > 0 && type.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var ms = new List<string>();
                        foreach (var method in type.Methods)
                            if (method.HasBody && method.Parameters.Count > 0 && method.Parameters[0].Type.FullName == "System.String")
                                ms.Add(method.Name);
                        if (ms.Count > 0) Console.WriteLine(type.FullName + " :: " + string.Join(",", ms.Distinct()));
                    }
                return 0;
            }
            if (args[0] == "stubscale")
            {
                // The simple DrawString overloads in this build draw inline and ignore any scale,
                // so rewrite them as a forward to the full overload, passing our fitted scale.
                string target = args[1], hookDll = args[2], output = args[3];
                int done = 0;
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    var batch = mod.Find("Microsoft.Xna.Framework.Graphics.SpriteBatch", false) ?? throw new Exception("SpriteBatch not found");
                    var vec2 = mod.Find("Microsoft.Xna.Framework.Vector2", false) ?? throw new Exception("Vector2 not found");
                    var zeroGetter = vec2.Methods.FirstOrDefault(mm => mm.Name == "get_Zero");
                    foreach (var method in batch.Methods)
                    {
                        if (!method.HasBody || method.Name != "DrawString") continue;
                        if (method.Parameters.Count != 5) continue;   // this + font + text + position + color
                        if (method.Parameters[2].Type.FullName != "System.String") continue;
                        bool isVec3 = method.Parameters[3].Type.TypeName == "Vector3";
                        if (!isVec3 && method.Parameters[3].Type.TypeName != "Vector2") continue;
                        var full = batch.Methods.FirstOrDefault(mm =>
                            mm.Name == "DrawString" && mm.HasBody &&
                            mm.Parameters.Count == (isVec3 ? 9 : 10) &&   // includes the hidden 'this'
                            mm.Parameters[2].Type.FullName == "System.String" &&
                            mm.Parameters[3].Type.TypeName == method.Parameters[3].Type.TypeName &&
                            mm.Parameters[7].Type.FullName == "System.Single");   // this+font+text+pos+color+rot+origin+scale
                        if (full == null) { Console.WriteLine("no full overload for " + method.FullName); continue; }
                        var body = method.Body;
                        body.Instructions.Clear();
                        body.Variables.Clear();
                        body.ExceptionHandlers.Clear();
                        body.InitLocals = false;
                        var il = body.Instructions;
                        il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[0]));   // this
                        il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[1]));   // font
                        il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[2]));   // text
                        il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[3]));   // position
                        il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[4]));   // color
                        il.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));                    // rotation
                        if (zeroGetter != null) il.Add(Instruction.Create(OpCodes.Call, zeroGetter));
                        else il.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));
                        if (zeroGetter == null) il.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));
                        // origin is a Vector2 on the stack
                        il.Add(Instruction.Create(OpCodes.Ldc_R4, 1f));
                        il.Add(Instruction.Create(OpCodes.Ldc_I4_0));                      // SpriteEffects.None
                        if (!isVec3) il.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));       // depth
                        il.Add(Instruction.Create(OpCodes.Call, full));
                        il.Add(Instruction.Create(OpCodes.Ret));
                        body.MaxStack = 16;
                        body.UpdateInstructionOffsets();
                        done++;
                        Console.WriteLine("stub-forwarded " + method.Name + "/5 (" + method.Parameters[3].Type.TypeName + ") -> " + full.Parameters.Count + " params");
                    }
                    mod.Write(output);
                }
                Console.WriteLine("done, " + done + " overloads forwarded");
                return done > 0 ? 0 : 1;
            }

            if (args[0] == "ildump")
            {
                // Print IL of methods whose type+name match the filters.
                string typeFilter = args.Length > 2 ? args[2] : "SpriteBatch";
                string nameFilter = args.Length > 3 ? args[3] : "DrawString";
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var type in mod.GetTypes())
                    {
                        if (type.Name.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            if (method.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            Console.WriteLine("== " + type.Name + "::" + method.Name + " PC=" + method.Parameters.Count + " (" + string.Join(", ", method.Parameters.Select(pp => pp.Name + ":" + pp.Type.TypeName)) + ") maxstack=" + method.Body.MaxStack + " locals=" + method.Body.Variables.Count);
                            foreach (var ins in method.Body.Instructions)
                                Console.WriteLine("   " + ins);
                        }
                    }
                }
                return 0;
            }

            if (args[0] == "listhooks")
            {
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var type in mod.GetTypes())
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            var calls = new List<string>();
                            foreach (var ins in method.Body.Instructions)
                                if (ins.OpCode == OpCodes.Call && ins.Operand is IMethod im && im.DeclaringType != null && im.DeclaringType.Name == "RuText")
                                    if (!calls.Contains(im.Name)) calls.Add(im.Name);
                            if (calls.Count > 0)
                                Console.WriteLine(type.FullName + "::" + method.Name + "(" + string.Join(", ", method.Parameters.Select(pp => pp.Type.TypeName)) + ")  [" + string.Join(",", calls) + "]");
                        }
                }
                return 0;
            }
            if (args[0] == "scalehook")
            {
                // Make DrawString shrink text that got longer than the English original.
                string target = args[1], hookDll = args[2], output = args[3];
                int patched = 0;
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    var ruType = hookMod.Find("RuHook.RuText", false) ?? throw new Exception("RuHook.RuText not found");
                    var scaleM = ruType.FindMethod("ScaleFor") ?? throw new Exception("ScaleFor not found");
                    var importer = new Importer(mod);
                    var scaleRef = (IMethod)importer.Import(scaleM);
                    foreach (var type in mod.GetTypes())
                    {
                        if (type.FullName != "Microsoft.Xna.Framework.Graphics.SpriteBatch") continue;
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            if (method.Name != "DrawString") continue;
                            if (method.Parameters.Count < 8) continue;
                            if (method.Parameters[2].Type.FullName != "System.String") continue;
                            string scaleType = method.Parameters[7].Type.FullName;
                            if (scaleType != "System.Single" && scaleType != "Microsoft.Xna.Framework.Vector2") continue;
                            var instrs = method.Body.Instructions;
                            if (HasRuCall(method, "ScaleFor")) continue;
                            var font = method.Parameters[1];
                            var text = method.Parameters[2];
                            var scale = method.Parameters[7];
                            if (scaleType == "System.Single")
                            {
                                instrs.Insert(0, Instruction.Create(OpCodes.Starg, scale));
                                instrs.Insert(0, Instruction.Create(OpCodes.Call, scaleRef));
                                instrs.Insert(0, Instruction.Create(OpCodes.Ldarg, scale));
                                instrs.Insert(0, Instruction.Create(OpCodes.Ldarg, text));
                                instrs.Insert(0, Instruction.Create(OpCodes.Ldarg, font));
                            }
                            else
                            {
                                var vec = mod.Find("Microsoft.Xna.Framework.Vector2", false) ?? throw new Exception("Vector2 not found");
                                var fx = vec.Fields.First(f => f.Name == "X");
                                var fy = vec.Fields.First(f => f.Name == "Y");
                                var kLocal = new Local(mod.CorLibTypes.Single);
                                method.Body.Variables.Add(kLocal);
                                var ins = new List<Instruction>();
                                // k = ScaleFor(font, text, 1f)
                                ins.Add(Instruction.Create(OpCodes.Ldarg, font));
                                ins.Add(Instruction.Create(OpCodes.Ldarg, text));
                                ins.Add(Instruction.Create(OpCodes.Ldc_R4, 1f));
                                ins.Add(Instruction.Create(OpCodes.Call, scaleRef));
                                ins.Add(Instruction.Create(OpCodes.Stloc, kLocal));
                                // scale.X *= k
                                ins.Add(Instruction.Create(OpCodes.Ldarga, scale));
                                ins.Add(Instruction.Create(OpCodes.Ldarga, scale));
                                ins.Add(Instruction.Create(OpCodes.Ldfld, fx));
                                ins.Add(Instruction.Create(OpCodes.Ldloc, kLocal));
                                ins.Add(Instruction.Create(OpCodes.Mul));
                                ins.Add(Instruction.Create(OpCodes.Stfld, fx));
                                // scale.Y *= k
                                ins.Add(Instruction.Create(OpCodes.Ldarga, scale));
                                ins.Add(Instruction.Create(OpCodes.Ldarga, scale));
                                ins.Add(Instruction.Create(OpCodes.Ldfld, fy));
                                ins.Add(Instruction.Create(OpCodes.Ldloc, kLocal));
                                ins.Add(Instruction.Create(OpCodes.Mul));
                                ins.Add(Instruction.Create(OpCodes.Stfld, fy));
                                ins.Reverse();
                                foreach (var one in ins) instrs.Insert(0, one);
                                instrs.UpdateInstructionOffsets();
                            }
                            if (method.Body.MaxStack < 8) method.Body.MaxStack = 8;
                            patched++;
                            Console.WriteLine("scale-patched " + method.Name + "/" + method.Parameters.Count + " (" + scaleType.Substring(scaleType.LastIndexOf('.') + 1) + ")");
                        }
                    }
                    mod.Write(output);
                }
                Console.WriteLine($"done, {patched} methods scale-patched");
                return patched > 0 ? 0 : 1;
            }
            if (args[0] == "hook")
            {
                string target = args[1], hookDll = args[2], output = args[3];
                int patched = 0;
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    var ruType = hookMod.Find("RuHook.RuText", false) ?? throw new Exception("RuHook.RuText not found");
                    var tMethod = ruType.FindMethod("T") ?? throw new Exception("T not found");
                    var fixMethod = ruType.FindMethod("Fix") ?? throw new Exception("Fix not found");
                    var importer = new Importer(mod);
                    var tRef = (IMethod)importer.Import(tMethod);
                    var fixRef = (IMethod)importer.Import(fixMethod);

                    foreach (var type in mod.GetTypes())
                    {
                        bool isBatch = type.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch";
                        bool isFont = type.FullName == "Microsoft.Xna.Framework.Graphics.SpriteFont";
                        if (!isBatch && !isFont) continue;
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            if (method.Name != "DrawString" && method.Name != "MeasureString") continue;
                            int textIdx = -1;
                            for (int i = 0; i < method.Parameters.Count; i++)
                                if (method.Parameters[i].Type.FullName == "System.String") { textIdx = i; break; }
                            if (textIdx < 0) continue;
                            var body = method.Body;
                            var instrs = body.Instructions;
                            if (HasRuCall(method, "T")) continue;
                            bool hasFont = textIdx >= 1 && method.Parameters[textIdx - 1].Type.FullName == "Microsoft.Xna.Framework.Graphics.SpriteFont";
                            if (hasFont)
                            {
                                // text = Fix(font, text)   (drops characters the font has no glyph for)
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Starg, method.Parameters[textIdx]));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Call, fixRef));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[textIdx]));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[textIdx - 1]));
                            }
                            // MeasureString must see the English original: DrawString shrinks the Russian
                            // text to the English footprint (ScaleFor), so measuring the English string keeps
                            // centering/right-align/wrapping consistent with what is actually drawn.
                            if (method.Name != "MeasureString")
                            {
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Starg, method.Parameters[textIdx]));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Call, tRef));
                                body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldarg, method.Parameters[textIdx]));
                            }
                            if (body.MaxStack < 8) body.MaxStack = 8;
                            body.Instructions.UpdateInstructionOffsets();
                            patched++;
                            Console.WriteLine($"patched {type.Name}::{method.Name}/{method.Parameters.Count}" + (hasFont ? " +fontfix" : ""));
                        }
                    }
                    mod.Write(output);
                }
                Console.WriteLine($"done, {patched} methods patched -> {output}");
                return patched > 0 ? 0 : 1;
            }
            if (args[0] == "ldstr")
            {
                int minLen = args.Length > 2 ? int.Parse(args[2]) : 3;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var type in mod.GetTypes())
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            foreach (var ins in method.Body.Instructions)
                            {
                                if (ins.OpCode != OpCodes.Ldstr) continue;
                                string s = ins.Operand as string;
                                if (s == null || s.Length < minLen) continue;
                                bool letters = false;
                                for (int i = 0; i < s.Length; i++) { char c = s[i]; if (char.IsLetter(c)) { letters = true; break; } }
                                if (!letters) continue;
                                if (seen.Add(s))
                                    Console.WriteLine(s.Replace("\r", " ").Replace("\n", "\\n").Replace("\t", "\\t"));
                            }
                        }
                }
                Console.Error.WriteLine("literals: " + seen.Count);
                return 0;
            }
            if (args[0] == "xrefstr")
            {
                string needle = args.Length > 2 ? args[2] : "engineering";
                string mode = args.Length > 3 ? args[3] : "exact";
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var type in mod.GetTypes())
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            var ins = method.Body.Instructions;
                            for (int i = 0; i < ins.Count; i++)
                            {
                                if (ins[i].OpCode != OpCodes.Ldstr) continue;
                                string s = ins[i].Operand as string;
                                if (s == null) continue;
                                bool hit = mode == "contains" ? s.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
                                                               : string.Equals(s, needle, StringComparison.OrdinalIgnoreCase);
                                if (!hit) continue;
                                bool nearGoto = false;
                                for (int k = i; k < Math.Min(ins.Count, i + 40); k++)
                                    if (ins[k].OpCode == OpCodes.Call && ins[k].Operand is IMethod cm && cm.Name == "goto_screen") nearGoto = true;
                                Console.WriteLine("HIT " + type.FullName + "::" + method.Name + " nearGoto=" + nearGoto + " at " + i + ": " + s);
                                if (nearGoto)
                                {
                                    int a = Math.Max(0, i - 15), b = Math.Min(ins.Count - 1, i + 45);
                                    for (int k = a; k <= b; k++) Console.WriteLine("   " + k + ": " + ins[k]);
                                }
                            }
                        }
                }
                return 0;
            }
            if (args[0] == "xref")
            {
                // xref <exe> <nameSubstr> [field|method|type]
                string needle = args[2];
                string kind = args.Length > 3 ? args[3].ToLowerInvariant() : "";
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var type in mod.GetTypes())
                    {
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            foreach (var ins in method.Body.Instructions)
                            {
                                string decl = null, nm = null;
                                if (ins.Operand is IField f && (kind == "" || kind == "field")) { decl = f.DeclaringType?.FullName; nm = f.Name; }
                                else if (ins.Operand is IMethod im && (kind == "" || kind == "method")) { decl = im.DeclaringType?.FullName; nm = im.Name; }
                                else if (ins.Operand is ITypeDefOrRef td && kind == "type") { decl = td.FullName; nm = td.Name; }
                                if (nm != null && nm.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                                    Console.WriteLine(type.FullName + "::" + method.Name + "  @ " + decl + (kind == "type" ? "" : "::" + nm) + "  -> " + ins);
                            }
                        }
                    }
                }
                return 0;
            }

            if (args[0] == "res")
            {
                using (var mod = ModuleDefMD.Load(args[1]))
                {
                    foreach (var r in mod.Resources)
                        Console.WriteLine(r.Name + "\t" + r.ResourceType);
                }
                return 0;
            }

            if (args[0] == "uiscale")
            {
                if (args.Length < 4) { Console.WriteLine("usage: uiscale <WTF.exe> <RuHook.dll> <out.exe>"); return 1; }
                string target = args[1], hookDll = args[2], output = args[3];
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    foreach (var t in mod.GetTypes())
                        foreach (var m in t.Methods)
                            if (m.HasBody)
                                foreach (var ins in m.Body.Instructions)
                                    if (ins.Operand is IMethod im && im.DeclaringType != null && im.DeclaringType.FullName == "RuHook.RuUi")
                                        throw new Exception("target already contains UI-scale calls; use a pristine WTF.exe");
                    var uiType = hookMod.Find("RuHook.RuUi", false) ?? throw new Exception("RuHook.RuUi not found");
                    var importer = new Importer(mod);
                    IMethod Import(string name)
                    {
                        var mm = uiType.Methods.FirstOrDefault(x => x.Name == name && x.IsStatic);
                        if (mm == null) throw new Exception("RuUi." + name + " not found");
                        return (IMethod)importer.Import(mm);
                    }
                    IMethod scaleInt = Import("ScaleInt");
                    IMethod scalePoint = Import("ScalePoint");
                    IMethod scaledMouse = Import("GetUiMouseState");
                    IMethod scaledBegin = Import("BeginScaled");
                    IMethod cursorSplit = Import("SeparateCursorBatch");
                    IMethod endBatch = Import("EndBatch");
                    IMethod scaleScissor = Import("ScaleScissor");
                    IMethod hudDim = Import("HudDim");
                    IMethod hudRect = Import("HudRect");
                    IMethod hudMouse = Import("GetHudMouseState");
                    IMethod hudVec = Import("HudVector");
                    IMethod hudConfigScale = Import("HudConfigScale");
                    IMethod unitScale = Import("UnitScale");
                    IMethod allowInventoryHud = Import("AllowInventoryHud");
                    IMethod refreshScreen = Import("RefreshScreen");
                    IMethod observedBegin = Import("BeginObserved");
                    IMethod crispBegin = Import("BeginCrisp");
                    IMethod suspendWidgets = Import("SuspendWidgets");
                    IMethod resumeWidgets = Import("ResumeWidgets");
                    IMethod copyScaled = Import("CopyScaledRect");
                    IMethod hudTooltipVec = Import("HudTooltipVector");

                    int begins = 0, ends = 0, mice = 0, viewports = 0, shipFields = 0, shipRects = 0, cursorSplits = 0, scissors = 0;
                    int hudViewports = 0, hudArgs = 0, hudMouseCount = 0, hudConfig = 0, screenRefresh = 0;
                    int extraBegins = 0, extraEnds = 0, uiFields = 0, uiRects = 0, invHud = 0, tooltips = 0;

                    var beginRules = new (string type, int[] indexes, int total)[]
                    {
                        ("CoOpSpRpG.RootMenuRev2", new[] { 0, 2 }, 3),
                        ("CoOpSpRpG.KeysConfig", new[] { 0 }, 1),
                        ("CoOpSpRpG.ProfileSelection", new[] { 0 }, 1),
                        ("CoOpSpRpG.LoadSaveScreen", new[] { 0 }, 1),
                        ("CoOpSpRpG.ShipDesignRev4", new[] { 6, 7 }, 8),
                        ("CoOpSpRpG.UNavigationRev2", new[] { 2, 3, 4, 5 }, 6),
                        ("CoOpSpRpG.ShipNavigationRev3", new[] { 15, 19 }, 20),
                        ("CoOpSpRpG.InGameMenuRev2", new[] { 0 }, 1),
                        ("CoOpSpRpG.ResearchScreenRev3", new[] { 0 }, 1),
                        ("CoOpSpRpG.HackingScreenRev2", new[] { 0 }, 1),
                        ("CoOpSpRpG.RankScreen", new[] { 0 }, 1),
                        ("CoOpSpRpG.RespawningRev2", new[] { 0 }, 1),
                        ("CoOpSpRpG.TutorialScreen", new[] { 0 }, 1),
                        ("CoOpSpRpG.MasteryScreen", new[] { 0 }, 1),
                    };
                    foreach (var rule in beginRules)
                    {
                        var t = mod.Find(rule.type, false) ?? throw new Exception("type missing: " + rule.type);
                        var draw = t.FindMethod("Draw") ?? throw new Exception("Draw missing: " + rule.type);
                        var res = PatchBeginCalls(draw, scaledBegin, rule.indexes);
                        if (res.total != rule.total || res.patched != rule.indexes.Length)
                            throw new Exception("unexpected Begin calls in " + rule.type + "::Draw: patched=" + res.patched + " of " + res.total + " (expected " + rule.indexes.Length + "/" + rule.total + ")");
                        RaiseStack(draw, 16);
                        begins += res.patched;
                        Console.WriteLine("ui-scale Begin " + rule.type + "::Draw " + res.patched + "/" + res.total);
                    }

                    var mouseRules = new[]
                    {
                        ("CoOpSpRpG.RootMenuRev2", "Update"),
                        ("CoOpSpRpG.KeysConfig", "UpdateInput"),
                        ("CoOpSpRpG.ProfileSelection", "UpdateInput"),
                        ("CoOpSpRpG.LoadSaveScreen", "UpdateInput"),
                        ("CoOpSpRpG.InGameMenuRev2", "Update"),
                        ("CoOpSpRpG.ResearchScreenRev3", "Update"),
                        ("CoOpSpRpG.HackingScreenRev2", "Update"),
                        ("CoOpSpRpG.RankScreen", "Update"),
                        ("CoOpSpRpG.RespawningRev2", "Update"),
                        ("CoOpSpRpG.TutorialScreen", "Update"),
                        ("CoOpSpRpG.MasteryScreen", "updateInput"),
                    };
                    foreach (var rule in mouseRules)
                    {
                        var t = mod.Find(rule.Item1, false) ?? throw new Exception("type missing: " + rule.Item1);
                        var upd = t.FindMethod(rule.Item2) ?? throw new Exception(rule.Item2 + " missing: " + rule.Item1);
                        int n = PatchMouseGetState(upd, scaledMouse);
                        if (n < 1) throw new Exception("no Mouse.GetState in " + rule.Item1 + "::" + rule.Item2);
                        mice += n;
                        Console.WriteLine("ui-scale mouse " + rule.Item1 + "::" + rule.Item2 + " " + n);
                    }

                    var invType = mod.Find("CoOpSpRpG.CharacterInventory", false) ?? throw new Exception("CharacterInventory missing");
                    var invDraw = invType.FindMethod("draw") ?? throw new Exception("CharacterInventory.draw missing");
                    invHud = PatchInventoryHudGuard(invDraw, allowInventoryHud);
                    if (invHud != 1) throw new Exception("unexpected CharacterInventory HUD guard count: " + invHud);
                    Console.WriteLine("ui-scale inventory HUD guard " + invHud);

                    var tooltipTargets = new[] { "CoOpSpRpG.UNavigationRev2", "CoOpSpRpG.ResearchScreenRev3" };
                    foreach (var typeName in tooltipTargets)
                    {
                        var tt = mod.Find(typeName, false) ?? throw new Exception("type missing: " + typeName);
                        int tn = 0;
                        foreach (var m in tt.Methods) tn += PatchTooltipPositions(m, hudTooltipVec);
                        if (tn < 1) throw new Exception("no ToolTip.position calls in " + typeName);
                        tooltips += tn;
                        Console.WriteLine("ui-scale tooltip " + typeName + " " + tn);
                    }

                    var endRules = new[]
                    {
                        ("CoOpSpRpG.RootMenuRev2", 3),
                        ("CoOpSpRpG.KeysConfig", 1),
                        ("CoOpSpRpG.ProfileSelection", 1),
                        ("CoOpSpRpG.LoadSaveScreen", 1),
                        ("CoOpSpRpG.UNavigationRev2", 6),
                        ("CoOpSpRpG.ShipNavigationRev3", 20),
                        ("CoOpSpRpG.InGameMenuRev2", 1),
                        ("CoOpSpRpG.ResearchScreenRev3", 1),
                        ("CoOpSpRpG.HackingScreenRev2", 1),
                        ("CoOpSpRpG.RankScreen", 1),
                        ("CoOpSpRpG.RespawningRev2", 1),
                        ("CoOpSpRpG.TutorialScreen", 1),
                        ("CoOpSpRpG.MasteryScreen", 1),
                    };
                    foreach (var rule in endRules)
                    {
                        var t = mod.Find(rule.Item1, false) ?? throw new Exception("type missing: " + rule.Item1);
                        var draw = t.FindMethod("Draw") ?? throw new Exception("Draw missing: " + rule.Item1);
                        int n = PatchBatchEndCalls(draw, endBatch);
                        if (n != rule.Item2) throw new Exception("unexpected End calls in " + rule.Item1 + "::Draw: " + n + " (want " + rule.Item2 + ")");
                        ends += n;
                    }

                    var vnavType = mod.Find("CoOpSpRpG.VNavigationRev3", false) ?? throw new Exception("VNavigationRev3 missing");
                    int vnavBegins = 0, vnavTotal = 0;
                    foreach (var m in vnavType.Methods)
                    {
                        var res = PatchBeginCalls(m, observedBegin, null);
                        vnavBegins += res.patched;
                        vnavTotal += res.total;
                    }
                    if (vnavTotal != 21 || vnavBegins != 21) throw new Exception("unexpected VNavigation Begin calls: " + vnavBegins + "/" + vnavTotal);
                    Console.WriteLine("ui-scale observe VNavigationRev3 " + vnavBegins + "/" + vnavTotal);
                    var vnavDrawUI = vnavType.FindMethod("drawUI") ?? throw new Exception("VNavigationRev3.drawUI missing");
                    var splitIns = vnavDrawUI.Body.Instructions;
                    Instruction firstWidgetCall = null, lastWidgetCall = null;
                    foreach (var ins in splitIns)
                    {
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetJournal", "Draw")) firstWidgetCall = ins;
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetShipStatus", "Draw")) lastWidgetCall = ins;
                    }
                    if (firstWidgetCall == null || lastWidgetCall == null) throw new Exception("VNavigation HUD widget range missing");
                    if (!(firstWidgetCall.Operand is IMethod fm) || fm.MethodSig.Params.Count != 2) throw new Exception("VNavigation WidgetJournal.Draw signature changed");
                    if (!(lastWidgetCall.Operand is IMethod lm) || lm.MethodSig.Params.Count != 1) throw new Exception("VNavigation WidgetShipStatus.Draw signature changed");
                    InsertWidgetSplit(vnavDrawUI, firstWidgetCall, lastWidgetCall, suspendWidgets, resumeWidgets);
                    Console.WriteLine("ui-scale widget split VNavigationRev3 drawUI");

                    var viewportTypes = new[]
                    {
                        "CoOpSpRpG.RootMenuRev2", "CoOpSpRpG.KeysConfig", "CoOpSpRpG.ProfileSelection",
                        "CoOpSpRpG.LoadSaveScreen",
                        "CoOpSpRpG.WidgetSettings", "CoOpSpRpG.WidgetProfile", "CoOpSpRpG.WidgetCodex",
                        "CoOpSpRpG.InGameMenuRev2", "CoOpSpRpG.ResearchScreenRev3",
                        "CoOpSpRpG.HackingScreenRev2", "CoOpSpRpG.RankScreen",
                        "CoOpSpRpG.RespawningRev2", "CoOpSpRpG.TutorialScreen",
                        "CoOpSpRpG.MasteryScreen",
                    };
                    foreach (var typeName in viewportTypes)
                    {
                        var t = mod.Find(typeName, false) ?? throw new Exception("type missing: " + typeName);
                        int n = 0;
                        foreach (var m in t.Methods) n += WrapViewportDimensions(m, scaleInt);
                        if (n < 1) throw new Exception("no viewport dimensions wrapped in " + typeName);
                        viewports += n;
                        Console.WriteLine("ui-scale viewport " + typeName + " " + n);
                    }

                    // HUD widgets use logical edge positions only while the interior screen renders
                    // them through a scaled batch; other screens keep the original physical layout.
                    var hudViewportTypes = new[]
                    {
                        "CoOpSpRpG.WidgetJournal", "CoOpSpRpG.WidgetChat", "CoOpSpRpG.WidgetSecProgress",
                        "CoOpSpRpG.WidgetStationMap", "CoOpSpRpG.WidgetAvatarStatus",
                        "CoOpSpRpG.WidgetLogistic", "CoOpSpRpG.WidgetMapQuests",
                    };
                    foreach (var typeName in hudViewportTypes)
                    {
                        var t = mod.Find(typeName, false) ?? throw new Exception("type missing: " + typeName);
                        int n = 0;
                        foreach (var m in t.Methods) n += WrapViewportDimensions(m, hudDim);
                        if (n < 1) throw new Exception("no HUD viewport dimensions wrapped in " + typeName);
                        hudViewports += n;
                        Console.WriteLine("ui-scale hud viewport " + typeName + " " + n);
                    }

                    var hudWidgetRules = new (string type, string method)[]
                    {
                        ("CoOpSpRpG.WidgetJournal", "Update"),
                        ("CoOpSpRpG.WidgetChat", "Update"),
                        ("CoOpSpRpG.WidgetParty", "Update"),
                        ("CoOpSpRpG.WidgetResources", "Update"),
                        ("CoOpSpRpG.WidgetInstanceQueue", "Update"),
                        ("CoOpSpRpG.WidgetSecProgress", "Update"),
                        ("CoOpSpRpG.WidgetStationMap", "Update"),
                        ("CoOpSpRpG.WidgetShipStatus", "Update"),
                        ("CoOpSpRpG.WidgetAvatarStatus", "Update"),
                        ("CoOpSpRpG.WidgetLogistic", "Update"),
                        ("CoOpSpRpG.WidgetMapQuests", "Update"),
                    };
                    foreach (var rule in hudWidgetRules)
                    {
                        var t = mod.Find(rule.type, false) ?? throw new Exception("type missing: " + rule.type);
                        var upd = t.FindMethod(rule.method) ?? throw new Exception(rule.method + " missing: " + rule.type);
                        int n = PatchHudMouseArgument(upd, hudRect);
                        if (n != 1) throw new Exception("rectangle mouse argument not patched in " + rule.type + "::" + rule.method);
                        hudArgs += n;
                        hudMouseCount += PatchMouseGetState(upd, hudMouse);
                    }

                    var shipStatusType = mod.Find("CoOpSpRpG.WidgetShipStatus", false) ?? throw new Exception("WidgetShipStatus missing");
                    int shipStatusViewports = 0;
                    foreach (var m in shipStatusType.Methods) shipStatusViewports += WrapViewportDimensions(m, scaleInt);
                    if (shipStatusViewports < 2) throw new Exception("too few viewport dimensions wrapped in WidgetShipStatus: " + shipStatusViewports);
                    viewports += shipStatusViewports;
                    Console.WriteLine("ui-scale viewport WidgetShipStatus " + shipStatusViewports);
                    foreach (var m in shipStatusType.Methods) hudConfig += PatchConfigUiScale(m, unitScale);
                    if (hudConfig != 4) throw new Exception("unexpected CONFIG.uiScale count in WidgetShipStatus: " + hudConfig);
                    Console.WriteLine("ui-scale hud config " + hudConfig);

                    var screenManagerType = mod.Find("CoOpSpRpG.SCREEN_MANAGER", false) ?? throw new Exception("SCREEN_MANAGER missing");
                    var gotoReally = screenManagerType.FindMethod("goto_screen_really") ?? throw new Exception("SCREEN_MANAGER.goto_screen_really missing");
                    screenRefresh = PatchReturnCalls(gotoReally, refreshScreen);
                    if (screenRefresh < 1) throw new Exception("goto_screen_really has no return to patch");
                    Console.WriteLine("ui-scale screen refresh " + screenRefresh);

                    string un = "CoOpSpRpG.UNavigationRev2";
                    var unavT = mod.Find(un, false) ?? throw new Exception("type missing: " + un);
                    int mapFields = 0;
                    var unavCreate = unavT.FindMethod("CreateElements") ?? throw new Exception("UNavigationRev2.CreateElements missing");
                    mapFields += WrapFieldsAll(unavCreate, un, scaleInt, "screenHeight");
                    var unavResize = unavT.FindMethod("resizeGui") ?? throw new Exception("UNavigationRev2.resizeGui missing");
                    mapFields += WrapFieldsAll(unavResize, un, scaleInt, "screenHeight");
                    if (mapFields != 2) throw new Exception("unexpected UNavigation legend layout wrap count: " + mapFields + " (want 2)");
                    var unavPos = unavT.FindMethod("positionThings") ?? throw new Exception("UNavigationRev2.positionThings missing");
                    int mapSpot = WrapFieldsBefore(unavPos, un, scaleInt,
                        ins => ins.OpCode == OpCodes.Stfld && ins.Operand is IField sf && sf.DeclaringType != null &&
                               sf.DeclaringType.FullName == un && sf.Name == "selectedWidgetSpot",
                        15, "screenWidth");
                    if (mapSpot != 1) throw new Exception("unexpected UNavigation selectedWidgetSpot wrap count: " + mapSpot + " (want 1)");
                    var unavDraw = unavT.FindMethod("Draw") ?? throw new Exception("UNavigationRev2.Draw missing");
                    int mapVec = WrapFieldsAll(unavDraw, un, hudVec, "mouseScreenPos");
                    if (mapVec != 2) throw new Exception("unexpected UNavigation mouse draw wrap count: " + mapVec + " (want 2)");
                    var unavInput = unavT.FindMethod("updateInput") ?? throw new Exception("UNavigationRev2.updateInput missing");
                    int mapRects = ScaleLocalRectangleCtors(unavInput, scalePoint);
                    if (mapRects != 2) throw new Exception("unexpected UNavigation local rectangle count: " + mapRects + " (want 2)");
                    Console.WriteLine("ui-scale UNavigation layout=" + mapFields + " spot=" + mapSpot + " mouseVec=" + mapVec + " rects=" + mapRects);

                    // ---- EVANavigation: scale only the block of HUD widgets in drawUI ----
                    string eva = "CoOpSpRpG.EVANavigation";
                    var evaT = mod.Find(eva, false) ?? throw new Exception("type missing: " + eva);
                    var evaDraw = evaT.FindMethod("Draw") ?? throw new Exception("EVANavigation.Draw missing");
                    var evaBeginMap = new Dictionary<int, IMethod> { { 5, observedBegin } };
                    var evaBeginRes = PatchBeginCallsMap(evaDraw, evaBeginMap);
                    if (evaBeginRes.total != 6 || evaBeginRes.patched != 1)
                        throw new Exception("unexpected EVA Begin calls: patched=" + evaBeginRes.patched + " of " + evaBeginRes.total + " (want 1/6)");
                    extraBegins += evaBeginRes.patched;
                    var evaUI = evaT.FindMethod("drawUI") ?? throw new Exception("EVANavigation.drawUI missing");
                    Instruction evaFirst = null, evaLast = null, evaResources = null;
                    foreach (var ins in evaUI.Body.Instructions)
                    {
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetChat", "Draw")) evaFirst = ins;
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetResources", "Draw")) evaResources = ins;
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetAvatarStatus", "Draw")) evaLast = ins;
                    }
                    if (evaFirst == null || evaLast == null || evaResources == null) throw new Exception("EVANavigation widget range missing");
                    Instruction evaGuardStart = FindNullGuardStart(evaUI.Body.Instructions, evaFirst);
                    Instruction evaOuterTarget = FindOuterBranchTargetAfter(evaUI.Body.Instructions, evaResources, evaLast);
                    if (evaGuardStart == null || evaOuterTarget == null) throw new Exception("EVANavigation widget guards changed");
                    evaUI.Body.Instructions.Insert(evaUI.Body.Instructions.IndexOf(evaOuterTarget) + 1, Instruction.Create(OpCodes.Call, resumeWidgets));
                    evaUI.Body.Instructions.Insert(evaUI.Body.Instructions.IndexOf(evaGuardStart), Instruction.Create(OpCodes.Call, suspendWidgets));
                    RaiseStack(evaDraw, 16);
                    RaiseStack(evaUI, 16);
                    Console.WriteLine("ui-scale EVANavigation begin=1/6 split=widgets");

                    // ---- EngineeringScreen: world render pass unscaled, then UI batch scaled ----
                    string eng = "CoOpSpRpG.EngineeringScreen";
                    var engT = mod.Find(eng, false) ?? throw new Exception("type missing: " + eng);
                    int engFields = 0;
                    var engInit = engT.FindMethod("Init") ?? throw new Exception("EngineeringScreen.Init missing");
                    engFields += WrapFieldsBefore(engInit, eng, scaleInt,
                        ins => IsCallTo(ins, "CoOpSpRpG.DesignStatBar", "set_position") ||
                               (ins.OpCode == OpCodes.Stfld && ins.Operand is IField ef && ef.DeclaringType != null &&
                                ef.DeclaringType.FullName == eng && ef.Name == "selectedPos"),
                        25, "screenWidth");
                    var engResize = engT.FindMethod("resize") ?? throw new Exception("EngineeringScreen.resize missing");
                    engFields += WrapFieldsBefore(engResize, eng, scaleInt,
                        ins => ins.OpCode == OpCodes.Stfld && ins.Operand is IField ef && ef.DeclaringType != null &&
                               ef.DeclaringType.FullName == eng && ef.Name == "selectedPos",
                        15, "screenWidth");
                    var engPos = engT.FindMethod("positionThings") ?? throw new Exception("EngineeringScreen.positionThings missing");
                    engFields += WrapFieldsBefore(engPos, eng, scaleInt,
                        ins => IsCallTo(ins, "CoOpSpRpG.DesignStatBar", "set_position"),
                        15, "screenWidth");
                    engFields += WrapFieldsBefore(engPos, eng, scaleInt,
                        ins => ins.OpCode == OpCodes.Newobj && ins.Operand is IMethod eim && eim.DeclaringType != null &&
                               eim.DeclaringType.FullName == "CoOpSpRpG.AnimatedButton",
                        20, "screenWidth", "screenHeight");
                    if (engFields != 8) throw new Exception("unexpected Engineering UI field wraps: " + engFields + " (want 8)");
                    uiFields += engFields;
                    var engInput = engT.FindMethod("updateInput") ?? throw new Exception("EngineeringScreen.updateInput missing");
                    int engRects = ScaleLocalRectangleCtors(engInput, scalePoint);
                    if (engRects != 1) throw new Exception("unexpected Engineering local rectangle count: " + engRects + " (want 1)");
                    uiRects += engRects;
                    RaiseStack(engInput, 8);
                    var engDraw = engT.FindMethod("Draw") ?? throw new Exception("EngineeringScreen.Draw missing");
                    var engBeginMap = new Dictionary<int, IMethod> { { 7, observedBegin } };
                    var engBeginRes = PatchBeginCallsMap(engDraw, engBeginMap);
                    if (engBeginRes.total != 8 || engBeginRes.patched != 1)
                        throw new Exception("unexpected Engineering Begin calls: patched=" + engBeginRes.patched + " of " + engBeginRes.total + " (want 1/8)");
                    extraBegins += engBeginRes.patched;
                    var engEndRes = PatchBatchEndCallsAt(engDraw, endBatch, new[] { 7 });
                    if (engEndRes.total != 8 || engEndRes.patched != 1)
                        throw new Exception("unexpected Engineering End calls: patched=" + engEndRes.patched + " of " + engEndRes.total + " (want 1/8)");
                    extraEnds += engEndRes.patched;
                    var engIns = engDraw.Body.Instructions;
                    Instruction statCall = null;
                    foreach (var ins in engIns)
                        if (IsCallTo(ins, "CoOpSpRpG.DesignStatBar", "draw")) statCall = ins;
                    if (statCall == null) throw new Exception("Engineering DesignStatBar::draw missing");
                    engIns.Insert(engIns.IndexOf(statCall), Instruction.Create(OpCodes.Call, suspendWidgets));
                    RaiseStack(engDraw, 16);
                    Console.WriteLine("ui-scale EngineeringScreen begin=1/8 end=1/8 fields=" + engFields + " rects=" + engRects);

                    // ---- LogisticsScreenRev3: spawn/clone UI layers are logical; world, overlay and cursor stay physical ----
                    string log = "CoOpSpRpG.LogisticsScreenRev3";
                    var logT = mod.Find(log, false) ?? throw new Exception("type missing: " + log);
                    int logFields = 0;
                    var logPos = logT.FindMethod("positionThings") ?? throw new Exception("LogisticsScreenRev3.positionThings missing");
                    logFields += WrapFieldsBefore(logPos, log, scaleInt,
                        ins => ins.OpCode == OpCodes.Stfld && ins.Operand is IField lf && lf.DeclaringType != null &&
                               lf.DeclaringType.FullName == log && lf.Name == "screenCenter",
                        12, "screenWidth", "screenHeight");
                    logFields += WrapViewportBefore(logPos, scaleInt, (list, idx) =>
                    {
                        if (list[idx].OpCode != OpCodes.Newobj) return false;
                        var im = list[idx].Operand as IMethod;
                        if (im == null || im.DeclaringType == null || im.DeclaringType.FullName != "CoOpSpRpG.AnimatedButton") return false;
                        for (int k = Math.Max(0, idx - 15); k < idx; k++)
                            if (list[k].OpCode == OpCodes.Ldstr && (string)list[k].Operand == "Spawn ship") return true;
                        return false;
                    }, 30);
                    if (logFields != 3) throw new Exception("unexpected Logistics UI field wraps: " + logFields + " (want 3)");
                    uiFields += logFields;
                    var logInput = logT.FindMethod("updateInput") ?? throw new Exception("LogisticsScreenRev3.updateInput missing");
                    Local logClick;
                    int logRects = InsertLogicalClickRect(logInput, copyScaled, out logClick);
                    if (logRects != 2) throw new Exception("unexpected Logistics button rectangle loads: " + logRects + " (want 2)");
                    uiRects += logRects;
                    RaiseStack(logInput, 12);
                    var logDraw = logT.FindMethod("Draw") ?? throw new Exception("LogisticsScreenRev3.Draw missing");
                    // 0-based Begin indexes: #6 spawn/fog, #7 pause+buttons, #11 WidgetLogistic+cursor.
                    var logBeginMap = new Dictionary<int, IMethod>
                    {
                        { 5, scaledBegin }, { 6, scaledBegin }, { 10, observedBegin }
                    };
                    var logBeginRes = PatchBeginCallsMap(logDraw, logBeginMap);
                    if (logBeginRes.total != 11 || logBeginRes.patched != 3)
                        throw new Exception("unexpected Logistics Begin calls: patched=" + logBeginRes.patched + " of " + logBeginRes.total + " (want 3/11)");
                    extraBegins += logBeginRes.patched;
                    var logEndRes = PatchBatchEndCallsAt(logDraw, endBatch, new[] { 5, 6 });
                    if (logEndRes.total != 11 || logEndRes.patched != 2)
                        throw new Exception("unexpected Logistics End calls: patched=" + logEndRes.patched + " of " + logEndRes.total + " (want 2/11)");
                    extraEnds += logEndRes.patched;
                    var logIns = logDraw.Body.Instructions;
                    Instruction logWidget = null;
                    foreach (var ins in logIns)
                        if (IsCallTo(ins, "CoOpSpRpG.WidgetLogistic", "Draw")) logWidget = ins;
                    if (logWidget == null) throw new Exception("Logistics WidgetLogistic::Draw missing");
                    int logWidgetIdx = logIns.IndexOf(logWidget);
                    logIns.Insert(logWidgetIdx, Instruction.Create(OpCodes.Call, suspendWidgets));
                    logIns.Insert(logWidgetIdx + 2, Instruction.Create(OpCodes.Call, resumeWidgets));
                    RaiseStack(logDraw, 16);
                    Console.WriteLine("ui-scale LogisticsScreenRev3 begin=3/11 end=2/11 fields=" + logFields + " rects=" + logRects);

                    string sd = "CoOpSpRpG.ShipDesignRev4";
                    var sdt = mod.Find(sd, false) ?? throw new Exception("type missing: " + sd);
                    // Component list and all its page-size updates.
                    foreach (var m in sdt.Methods)
                        shipFields += WrapFieldsBefore(m, sd, scaleInt,
                            ins => IsCallTo(ins, "CoOpSpRpG.ModMenuList", "buildCategory"), 14, "screenHeight");
                    // Top/file/stats/pagination panels are plain UI drawn in a scaled batch.
                    foreach (var m in sdt.Methods)
                    {
                        if (m.Name == "createElemenets" || m.Name == "positionUIElements" || m.Name == "buildContextHelpRendering")
                            shipFields += WrapFieldsAll(m, sd, scaleInt, "screenWidth", "screenHeight");
                    }
                    // Initial positions of the context-help rows and history strip are UI coordinates.
                    foreach (var m in sdt.Methods)
                        shipFields += WrapFieldsBefore(m, sd, scaleInt,
                            ins => ins.OpCode == OpCodes.Stfld && ins.Operand is IField sf && sf.DeclaringType != null &&
                                   sf.DeclaringType.FullName == sd && (sf.Name == "contextRenderingPosFirst" || sf.Name == "contextRenderingPosSecond" || sf.Name == "historyOffest"),
                            15, "screenWidth", "screenHeight");
                    // Repositioning of the four UI panels inside resize().
                    var resizeM = sdt.FindMethod("resize") ?? throw new Exception("ShipDesignRev4.resize missing");
                    shipFields += WrapFieldsBefore(resizeM, sd, scaleInt,
                        ins => IsCallTo(ins, null, "reposition"), 15, "screenWidth", "screenHeight");

                    var updateInput = sdt.FindMethod("updateInput") ?? throw new Exception("ShipDesignRev4.updateInput missing");
                    shipRects = PatchRectangleMouseHotspots(updateInput, scalePoint);
                    if (shipRects != 2)
                        throw new Exception("unexpected designer hotspot count: " + shipRects + " (want 2)");
                    int statsGuards = PatchStatsMenuMouseGuard(updateInput, scaleInt);
                    if (statsGuards != 1)
                        throw new Exception("unexpected stats-menu mouse guard count: " + statsGuards + " (want 1)");
                    RaiseStack(updateInput, 8);
                    var drawM = sdt.FindMethod("Draw") ?? throw new Exception("ShipDesignRev4.Draw missing");
                    cursorSplits = InjectCursorBatchSplit(drawM, cursorSplit);
                    if (cursorSplits != 1)
                        throw new Exception("unexpected cursor batch split count: " + cursorSplits + " (want 1)");
                    RaiseStack(drawM, 16);

                    int sdEnds = PatchBatchEndCalls(drawM, endBatch);
                    if (sdEnds < 8) throw new Exception("too few SpriteBatch.End calls in ShipDesignRev4::Draw: " + sdEnds);
                    ends += sdEnds;
                    var scrollType = mod.Find("CoOpSpRpG.ScrollCanvas", false) ?? throw new Exception("ScrollCanvas missing");
                    var scrollDraw = scrollType.FindMethod("Draw") ?? throw new Exception("ScrollCanvas.Draw missing");
                    scissors = PatchScrollCanvasScissor(scrollDraw, scaleScissor);
                    if (scissors != 1) throw new Exception("unexpected ScrollCanvas scissor patch count: " + scissors);
                    RaiseStack(scrollDraw, 8);

                    if (shipFields < 20) throw new Exception("too few designer layout coordinates wrapped: " + shipFields);

                    // ---- tutorial: reload while at the "Dock with the nearby station" stage ----
                    // Tutorial1.writeData() clamps stage 13 (dock + green arrow) down to 12, but the
                    // state machine has no case 12, so after a reload the quest stalls forever and the
                    // green arrow never comes back.  Re-arm the dock stage (6) whenever that state loads.
                    var tutType = mod.Find("CoOpSpRpG.Tutorial1", false) ?? throw new Exception("Tutorial1 missing");
                    var tutTest = tutType.FindMethod("test") ?? throw new Exception("Tutorial1.test missing");
                    var trigType = mod.Find("CoOpSpRpG.TriggerEvent", false) ?? throw new Exception("TriggerEvent missing");
                    var stageField = trigType.Fields.FirstOrDefault(ff => ff.Name == "stage") ?? throw new Exception("TriggerEvent.stage missing");
                    {
                        var body = tutTest.Body;
                        var ins = body.Instructions;
                        var first = ins[0];
                        ins.Insert(0, Instruction.Create(OpCodes.Stfld, stageField));
                        ins.Insert(0, Instruction.Create(OpCodes.Ldc_I4_6));
                        ins.Insert(0, Instruction.Create(OpCodes.Ldarg_0));
                        ins.Insert(0, Instruction.Create(OpCodes.Bne_Un, first));
                        ins.Insert(0, Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)12));
                        ins.Insert(0, Instruction.Create(OpCodes.Ldfld, stageField));
                        ins.Insert(0, Instruction.Create(OpCodes.Ldarg_0));
                        if (tutTest.Body.MaxStack < 8) tutTest.Body.MaxStack = 8;
                        Console.WriteLine("tutorial stage-12 repair injected into Tutorial1.test");
                    }

                    // ---- crisp sampler for the UI batches 1.0.10 still magnified with bilinear filtering ----
                    // BeginWithState only forces the nearest-neighbour sampler on BeginScaled batches without
                    // a custom effect and without the scaled-viewport trick.  These six batches draw UI that
                    // is already magnified by CONFIG.uiScale (self-scaled coordinates, crew panel, HUD widgets
                    // through the spriteBasic "viewport" trick, the cargo popup, tooltips, heat/capacity
                    // gauges) or are not scaled at all by this mode, so they kept Linear/LinearWrap and
                    // blurred at a non-integer GUI scale.  Their indexes are the original 0-based Begin
                    // order of the method (counted over SpriteBatch.Begin and the RuUi replacements above).
                    var crispRules = new (string type, string method, int[] indexes, int total)[]
                    {
                        ("CoOpSpRpG.ToolTip", "draw", new[] { 0 }, 1),
                        ("CoOpSpRpG.ShipNavigationRev3", "Draw", new[] { 14, 17 }, 20),
                        ("CoOpSpRpG.VNavigationRev3", "drawGraphs", new[] { 0 }, 1),
                        ("CoOpSpRpG.LogisticsScreenRev3", "Draw", new[] { 8 }, 11),
                        ("CoOpSpRpG.MPHullManager", "Draw", new[] { 8 }, 11),
                    };
                    int crispBegins = 0;
                    foreach (var rule in crispRules)
                    {
                        var ct = mod.Find(rule.type, false) ?? throw new Exception("type missing: " + rule.type);
                        var cm = ct.FindMethod(rule.method) ?? throw new Exception(rule.method + " missing: " + rule.type);
                        var cres = PatchUiBeginCallsMap(cm, crispBegin, rule.indexes);
                        if (cres.total != rule.total || cres.patched != rule.indexes.Length)
                            throw new Exception("unexpected UI Begin calls in " + rule.type + "::" + rule.method + ": patched=" + cres.patched + " of " + cres.total + " (expected " + rule.indexes.Length + "/" + rule.total + ")");
                        crispBegins += cres.patched;
                        Console.WriteLine("ui-scale crisp " + rule.type + "::" + rule.method + " " + cres.patched + "/" + cres.total);
                    }
                    if (crispBegins != 6) throw new Exception("unexpected crisp UI Begin total: " + crispBegins);
                    Console.WriteLine("ui-scale crisp total=" + crispBegins);

                    foreach (var t in mod.GetTypes())
                        foreach (var m in t.Methods)
                        {
                            if (!m.HasBody) continue;
                            m.Body.SimplifyBranches();
                            m.Body.OptimizeBranches();
                            m.Body.UpdateInstructionOffsets();
                        }
                    mod.Write(output);
                    Console.WriteLine("ui-scale totals: begins=" + begins + " ends=" + ends + " mice=" + mice + " viewports=" + viewports +
                                      " shipFields=" + shipFields + " shipRects=" + shipRects + " statsGuards=" + statsGuards + " cursorSplits=" + cursorSplits + " scissors=" + scissors +
                                      " hudViewports=" + hudViewports + " hudArgs=" + hudArgs + " hudMouse=" + hudMouseCount + " hudConfig=" + hudConfig + " screenRefresh=" + screenRefresh +
                                      " extraBegins=" + extraBegins + " extraEnds=" + extraEnds + " uiFields=" + uiFields + " uiRects=" + uiRects + " invHud=" + invHud + " tooltips=" + tooltips);
                }
                return 0;
            }

            if (args[0] == "testsupport")
            {
                // Test-only instrumentation of a sandbox copy of MonoGame.Framework.dll:
                //  - Mouse/Keyboard states come from RuTest (synthetic input, no cursor hijack)
                //  - Game.IsActive is always true
                //  - every DrawString records the final translated text it is about to draw
                // The hook DLL used here must be built with -p:ZFTestRig=1.
                if (args.Length < 4) { Console.WriteLine("usage: testsupport <MonoGame.dll> <RuHookTest.dll> <out.dll>"); return 1; }
                string target = args[1], hookDll = args[2], output = args[3];
                using (var hookMod = ModuleDefMD.Load(hookDll))
                using (var mod = ModuleDefMD.Load(target))
                {
                    var ruType = hookMod.Find("RuHook.RuTest", false) ?? throw new Exception("RuHook.RuTest not found; build RuHook with ZFTestRig=1");
                    var importer = new Importer(mod);
                    var noteDrawRef = (IMethod)importer.Import(ruType.FindMethod("NoteDraw") ?? throw new Exception("NoteDraw missing"));
                    int replaced = 0, draws = 0;

                    var mouseStateType = mod.Find("Microsoft.Xna.Framework.Input.MouseState", false) ?? throw new Exception("MouseState type missing");
                    var kbStateType = mod.Find("Microsoft.Xna.Framework.Input.KeyboardState", false) ?? throw new Exception("KeyboardState type missing");
                    var mouseType = mod.Find("Microsoft.Xna.Framework.Input.Mouse", false) ?? throw new Exception("Mouse type missing");
                    var kbType = mod.Find("Microsoft.Xna.Framework.Input.Keyboard", false) ?? throw new Exception("Keyboard type missing");

                    // Synthetic state lives in static fields inside MonoGame.  GetState() is replaced
                    // by "ldsfld RuSyntheticInput; ret"; RuTest sets the fields via reflection each tick.
                    // This avoids a MonoGame -> RuHook call whose signature carries a MonoGame value
                    // type (that circular reference made the CLR reject the call at JIT time).
                    var mouseField = new FieldDefUser("RuSyntheticInput", new FieldSig(mouseStateType.ToTypeSig()), FieldAttributes.Assembly | FieldAttributes.Static);
                    mouseType.Fields.Add(mouseField);
                    var kbField = new FieldDefUser("RuSyntheticInput", new FieldSig(kbStateType.ToTypeSig()), FieldAttributes.Assembly | FieldAttributes.Static);
                    kbType.Fields.Add(kbField);

                    foreach (var m in mouseType.Methods)
                    {
                        if (!m.HasBody) continue;
                        if (m.Name == "GetState" && m.ReturnType.FullName == "Microsoft.Xna.Framework.Input.MouseState" && m.Parameters.Count <= 1)
                        {
                            ReplaceBody(m, Instruction.Create(OpCodes.Ldsfld, mouseField), Instruction.Create(OpCodes.Ret));
                            replaced++;
                        }
                        else if (m.Name == "SetPosition" && m.Parameters.Count == 2 &&
                                 m.Parameters[0].Type.FullName == "System.Int32" && m.Parameters[1].Type.FullName == "System.Int32")
                        {
                            // Never move the real desktop cursor.  Synthetic tests position the mouse explicitly.
                            ReplaceBody(m, Instruction.Create(OpCodes.Ret));
                            replaced++;
                        }
                    }
                    foreach (var m in kbType.Methods)
                    {
                        if (!m.HasBody) continue;
                        if (m.Name == "GetState" && m.ReturnType.FullName == "Microsoft.Xna.Framework.Input.KeyboardState" && m.Parameters.Count <= 1)
                        {
                            ReplaceBody(m, Instruction.Create(OpCodes.Ldsfld, kbField), Instruction.Create(OpCodes.Ret));
                            replaced++;
                        }
                    }
                    var gameType = mod.Find("Microsoft.Xna.Framework.Game", false) ?? throw new Exception("Game type missing");
                    foreach (var m in gameType.Methods)
                    {
                        if (!m.HasBody) continue;
                        if (m.Name == "get_IsActive")
                        {
                            ReplaceBody(m, Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Ret));
                            replaced++;
                        }
                    }

                    var batchType = mod.Find("Microsoft.Xna.Framework.Graphics.SpriteBatch", false) ?? throw new Exception("SpriteBatch type missing");
                    var v2 = mod.Find("Microsoft.Xna.Framework.Vector2", false) ?? throw new Exception("Vector2 type missing");
                    var v3 = mod.Find("Microsoft.Xna.Framework.Vector3", false) ?? throw new Exception("Vector3 type missing");
                    var v2x = v2.Fields.First(f => f.Name == "X");
                    var v2y = v2.Fields.First(f => f.Name == "Y");
                    var v3x = v3.Fields.First(f => f.Name == "X");
                    var v3y = v3.Fields.First(f => f.Name == "Y");
                    foreach (var m in batchType.Methods)
                    {
                        if (!m.HasBody || m.Name != "DrawString") continue;
                        int fontIdx = -1, textIdx = -1, posIdx = -1;
                        for (int i = 0; i < m.Parameters.Count; i++)
                        {
                            string tn = m.Parameters[i].Type.FullName;
                            if (tn == "Microsoft.Xna.Framework.Graphics.SpriteFont") fontIdx = i;
                            else if (tn == "System.String") textIdx = i;
                            else if (posIdx < 0 && textIdx >= 0 && (tn == "Microsoft.Xna.Framework.Vector2" || tn == "Microsoft.Xna.Framework.Vector3")) posIdx = i;
                        }
                        if (fontIdx < 0 || textIdx < 0 || posIdx < 0) continue;
                        // The hook prefix ends with "starg text" (the Fix/T result). Log just after it.
                        int insertAt = -1;
                        for (int i = 0; i < Math.Min(m.Body.Instructions.Count, 24); i++)
                        {
                            var ins = m.Body.Instructions[i];
                            if (ins.OpCode == OpCodes.Starg && ins.Operand == m.Parameters[textIdx]) { insertAt = i + 1; break; }
                        }
                        if (insertAt < 0) { Console.WriteLine("skip (not hooked): " + m.FullName); continue; }
                        bool isVec3 = m.Parameters[posIdx].Type.FullName == "Microsoft.Xna.Framework.Vector3";
                        var seq = new List<Instruction>
                        {
                            Instruction.Create(OpCodes.Ldarg, m.Parameters[fontIdx]),
                            Instruction.Create(OpCodes.Ldarg, m.Parameters[textIdx]),
                            Instruction.Create(OpCodes.Ldarga, m.Parameters[posIdx]),
                            Instruction.Create(OpCodes.Ldfld, isVec3 ? (IField)v3x : v2x),
                            Instruction.Create(OpCodes.Ldarga, m.Parameters[posIdx]),
                            Instruction.Create(OpCodes.Ldfld, isVec3 ? (IField)v3y : v2y),
                            Instruction.Create(OpCodes.Call, noteDrawRef),
                        };
                        for (int k = 0; k < seq.Count; k++) m.Body.Instructions.Insert(insertAt + k, seq[k]);
                        if (m.Body.MaxStack < 16) m.Body.MaxStack = 16;
                        m.Body.Instructions.UpdateInstructionOffsets();
                        draws++;
                        Console.WriteLine("draw-log " + m.FullName);
                    }

                    mod.Write(output);
                    Console.WriteLine("testsupport replaced=" + replaced + " draws=" + draws + " -> " + output);
                    return replaced > 0 && draws > 0 ? 0 : 1;
                }
            }

            Console.WriteLine("unknown mode");
            return 1;
        }

        static void ReplaceBody(MethodDef m, params Instruction[] newInstrs)
        {
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();
            foreach (var ins in newInstrs) m.Body.Instructions.Add(ins);
            m.Body.MaxStack = 16;
            m.Body.Instructions.UpdateInstructionOffsets();
        }
    }
}
