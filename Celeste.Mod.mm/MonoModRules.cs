using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.InlineRT;
using MonoMod.Utils;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using ICustomAttributeProvider = Mono.Cecil.ICustomAttributeProvider;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodImplAttributes = Mono.Cecil.MethodImplAttributes;

namespace MonoMod {
#region Helper Patch Attributes
    /// <summary>
    /// Make the marked method the new entry point.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.MakeEntryPoint))]
    class MakeEntryPointAttribute : Attribute { }

    /// <summary>
    /// Helper for patching methods force-implemented by an interface
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchInterface))]
    class PatchInterfaceAttribute : Attribute { }

    /// <summary>
    /// Forcibly changes a given member's name.
    /// </summary>
    [MonoModCustomAttribute(nameof(MonoModRules.ForceName))]
    class ForceNameAttribute : Attribute {
        public ForceNameAttribute(string name) {}
    }

    /// <summary>
    /// Patches the attributed method to replace _initblk calls with the initblk opcode.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchInitblk))]
    class PatchInitblkAttribute : Attribute { }

    /// <summary>
    /// Patches an extern method to be stubbed. Uses default values for return type / out-parameters
    /// </summary>
    [MonoModIfFlag("Headless")]
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchStubExtern))]
    class PatchStubExternAttribute : Attribute { }

    /// <summary>
    /// Forces NoInlining onto a given member.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.ForceNoInlining))]
    class ForceNoInliningAttribute : Attribute { }
    
    /// <summary>
    /// Forces AggressiveInlining onto a given member. Works for methods as well as properties.
    /// </summary>
    [MonoModCustomAttribute(nameof(MonoModRules.ForceAggressiveInlining))]
    class ForceAggressiveInliningAttribute : Attribute { }
    
    /// <summary>
    /// Forces the given member to be sealed. Works for methods as well as properties.
    /// </summary>=
    [MonoModCustomAttribute(nameof(MonoModRules.ForceSealed))]
    class ForceSealedAttribute : Attribute { }
#endregion

    static partial class MonoModRules {

        public enum PatchTarget {
            Game, GameDependency, Mod
        }

        public static readonly AssemblyNameReference CelesteAsmRef = new AssemblyNameReference("Celeste", new Version(1, 0, 0, 0));
        public static readonly PatchTarget RulesPatchTarget;
        public static ModuleDefinition RulesModule;

        static MonoModRules() {
            // Note: It may actually be too late to set this to false.
            MonoModRule.Modder.MissingDependencyThrow = false;

            // Always write portable PDBs
            if (MonoModRule.Modder.WriterParameters.WriteSymbols) {
                if (AppDomain.CurrentDomain.GetData("Everest_SymbolFileDirectory") is string path)
                    MonoModRule.Modder.WriterParameters.SymbolWriterProvider = new RedirectedPdbWriterProvider(path, new PortablePdbWriterProvider());
                else
                    MonoModRule.Modder.WriterParameters.SymbolWriterProvider = new PortablePdbWriterProvider();
            }

            // Get our own ModuleDefinition (this is the best way to do this afaik)
            string execModName = Assembly.GetExecutingAssembly().GetName().Name;
            RulesModule = MonoModRule.Modder.DependencyMap.Keys.First(mod =>
                execModName == $"{mod.Name.Substring(0, mod.Name.Length - 4)}.MonoModRules [MMILRT, ID:{MonoModRulesManager.GetId(MonoModRule.Modder)}]"
            );

            // Determine the patch targets
            if (MonoModRule.Modder.Mods.Contains(RulesModule)) {
                if (MonoModRule.Modder.FindType("Celeste.Celeste")?.SafeResolve()?.Scope == MonoModRule.Modder.Module)
                    RulesPatchTarget = PatchTarget.Game;
                else
                    RulesPatchTarget = PatchTarget.GameDependency;
            } else {
                RulesPatchTarget = PatchTarget.Mod;
            }

            // Initialize the appropriate rules
            InitCommonRules(MonoModRule.Modder);
            switch (RulesPatchTarget) {
                case PatchTarget.Game:
                    MonoModRule.Modder.Log($"[{RulesModule.Assembly.Name.Name}] Patching game executable...");
                    InitGameRules(MonoModRule.Modder);
                    break;
                case PatchTarget.GameDependency:
                    MonoModRule.Modder.Log($"[{RulesModule.Assembly.Name.Name}] Patching game dependency...");
                    InitDependencyRules(MonoModRule.Modder);
                    break;
                case PatchTarget.Mod:
                    MonoModRule.Modder.Log($"[{RulesModule.Assembly.Name.Name}] Patching mod executable...");
                    InitModRules(MonoModRule.Modder);
                    break;
            }

            // Null out the rules module reference once we are done patching
            // Note that MonoMod loads a separate copy of the rules type for each mod we patch (:catresort:)
            // So this doesn't break anything, however it prevents leaking the rules module definition
            MonoModRule.Modder.PostProcessors += _ => RulesModule = null;
        }

        private static void InitCommonRules(MonoModder modder) {
            // Check the modder version
            string monoModderAsmName = typeof(MonoModder).Assembly.GetName().Name;
            AssemblyNameReference monoModderAsmRef = RulesModule.AssemblyReferences.First(a => a.Name == monoModderAsmName);
            if (MonoModder.Version < monoModderAsmRef.Version)
                throw new Exception($"Unexpected version of MonoMod patcher: {MonoModder.Version} (expected {monoModderAsmRef.Version}+)");

            // Data is set by MiniInstaller
            MonoModRule.Flag.Set("Headless", (bool?)AppDomain.CurrentDomain.GetData("Everest_IsHeadless") ?? false);

            // Add common post processor
            modder.PostProcessors += CommonPostProcessor;

            // For the methods that will land in the vanilla namespace from everest patches
            // run the no inlining criteria on those too.
            // MonoMod will nuke the inlining configuration of vanilla methods when
            // those are replaced, this is why this needs to be recalculated.
            // Also find the non-orig_ counterparts of orig_ methods to run the no inlining criteria on them,
            // since those are hooked often.
            foreach (TypeDefinition typeDef in RulesModule.Types) {
                AddNoInliningToRulesModule(typeDef);
            }
            return;

            static void AddNoInliningToRulesModule(TypeDefinition type) {
                HashSet<string> origMethods = [];
                foreach (MethodDefinition method in type.Methods) {
                    if (method.Name.StartsWith("orig_")) {
                        string targetName = method.Name["orig_".Length..];
                        origMethods.Add(targetName);
                    }
                }
                foreach (MethodDefinition method in type.Methods) {
                    // 2 cases: replaced methods and non-orig_ counterpart of orig_ methods (and also those which use an attribute instead of the orig_ syntax).
                    if ((method.HasCustomAttribute("MonoMod.MonoModReplace") 
                         || method.HasCustomAttribute("MonoMod.MonoModOriginalName") || origMethods.Contains(method.Name)) 
                        && method.Body.CodeSize >= 20 && (method.ImplAttributes & MethodImplAttributes.AggressiveInlining) == 0) {
                        method.ImplAttributes |= MethodImplAttributes.NoInlining;
                    }
                }
                
                foreach (TypeDefinition nestedTypeDef in type.NestedTypes) {
                    AddNoInliningToRulesModule(nestedTypeDef);
                }
            }
        }

        public static void CommonPostProcessor(MonoModder modder) {
            // Replace assembly name versions (fixes stubbed steam DLLs under Linux)
            foreach (AssemblyNameReference asmRef in modder.Module.AssemblyReferences) {
                ModuleDefinition dep = modder.DependencyMap[modder.Module].FirstOrDefault(mod => mod.Assembly.Name.Name == asmRef.Name);
                if (dep != null)
                    asmRef.Version = dep.Assembly.Name.Version;
            }

            // Post process types
            foreach (TypeDefinition type in modder.Module.Types)
                PostProcessType(modder, type);
        }

        private static void PostProcessType(MonoModder modder, TypeDefinition type) {
            // Fix enumerator decompilation
            if (type.IsCompilerGeneratedEnumerator())
                FixEnumeratorDecompile(type);

            foreach (MethodDefinition method in type.Methods) {
                // Run method processors
                OnPostProcessMethod?.Invoke(modder, method);

                // Fix short-long opcodes
                method.FixShortLongOps();
            }

            // Post-process nested types
            foreach (TypeDefinition nested in type.NestedTypes)
                PostProcessType(modder, nested);
        }

        private static event Action<MonoModder, MethodDefinition> OnPostProcessMethod;

#region Commmon Helper Methods
        public static AssemblyName GetRulesAssemblyRef(string name) => Assembly.GetExecutingAssembly().GetReferencedAssemblies().First(asm => asm.Name.Equals(name));

        public static bool ReplaceAssemblyRefs(MonoModder modder, Func<AssemblyNameReference, bool> filter, AssemblyName newRef) {
            // Check if the module has a reference affected by the filter
            if (!modder.Module.AssemblyReferences.Any(filter))
                return false;

            // Add new dependency and map it, if it not already exist
            bool hasNewRef = modder.Module.AssemblyReferences.Any(asmRef => asmRef.Name == newRef.Name);
            if (!hasNewRef) {
                AssemblyNameReference asmRef = new AssemblyNameReference(newRef.Name, newRef.Version);
                modder.Log($"[Celeste.Mod.mm] Adding assembly reference to {asmRef.FullName}");
                modder.Module.AssemblyReferences.Add(asmRef);
                modder.MapDependency(modder.Module, asmRef);
            }

            // Replace old references
            ModuleDefinition newModule = modder.DependencyMap[modder.Module].First(mod => mod.Assembly.Name.Name == newRef.Name);

            for (int i = 0; i < modder.Module.AssemblyReferences.Count; i++) {
                AssemblyNameReference asmRef = modder.Module.AssemblyReferences[i];
                if(!filter(asmRef))
                    continue;

                // Remove dependency
                modder.Log($"[Celeste.Mod.mm] Replacing assembly reference {asmRef.FullName} -> {newRef.FullName}");
                modder.Module.AssemblyReferences.RemoveAt(i--);
                modder.DependencyMap[modder.Module].RemoveAll(dep => dep.Assembly.FullName == asmRef.FullName);
                modder.RelinkModuleMap[asmRef.Name] = newModule;
            }

            return !hasNewRef;
        }

        private static bool RelinkAgainstFNA(MonoModder modder) {
            // Check if the module references either XNA or FNA
            if (!modder.Module.AssemblyReferences.Any(asmRef => asmRef.Name == "FNA" || asmRef.Name.StartsWith("Microsoft.Xna.Framework")))
                return false;

            // Replace XNA assembly references with FNA ones
            bool didReplaceXNA = ReplaceAssemblyRefs(MonoModRule.Modder, static asm => asm.Name.StartsWith("Microsoft.Xna.Framework"), GetRulesAssemblyRef("FNA"));

            // Ensure that FNA.dll can be loaded
            if (MonoModRule.Modder.FindType("Microsoft.Xna.Framework.Game")?.SafeResolve() == null)
                throw new Exception("Failed to resolve Microsoft.Xna.Framework.Game");

            return didReplaceXNA;
        }
#endregion

#region Helper Patches
        public static void MakeEntryPoint(MethodDefinition method, CustomAttribute attrib) {
            MonoModRule.Modder.Module.EntryPoint = method;
        }

        public static void PatchInterface(MethodDefinition method, CustomAttribute attrib) {
            MethodAttributes flags = MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
            method.Attributes |= flags;
        }

        public static void ForceName(ICustomAttributeProvider cap, CustomAttribute attrib) {
            if (cap is IMemberDefinition member)
                member.Name = (string) attrib.ConstructorArguments[0].Value;
        }

        public static void PatchInitblk(ILContext il, CustomAttribute attrib) {
            bool match = false;

            ILCursor c = new ILCursor(il);
            while (c.TryGotoNext(i => i.MatchCall(out MethodReference mref) && mref.Name == "_initblk")) {
                c.Next.OpCode = OpCodes.Initblk;
                c.Next.Operand = null;
                match = true;
            }

            if (!match) {
                throw new Exception("No call to _initblk found in " + il.Method.FullName + "!");
            }
        }

        public static void PatchStubExtern(MethodDefinition method, CustomAttribute attrib) {
            method.Attributes &= ~(MethodAttributes.PInvokeImpl | MethodAttributes.CompilerControlled | MethodAttributes.HideBySig);

            ILContext il = new ILContext(method);
            ILCursor cursor = new ILCursor(il);

            TypeDefinition returnType = method.ReturnType.Resolve();

            // Insert 'outParam = default;'
            foreach (ParameterDefinition param in method.Parameters) {
                if (!param.IsOut) continue;

                TypeDefinition paramType = param.ParameterType.Resolve();
                TypeReference enumType = paramType.IsEnum ? GetEnumUnderlyingType(paramType) : null;

                if (paramType.FullName is "System.Byte" or "System.SByte" || enumType?.FullName is "System.Byte" or "System.SByte") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcI4(0);
                    cursor.EmitStindI1();
                } else if (paramType.FullName is "System.Int16" or "System.UInt16" || enumType?.FullName is "System.Int16" or "System.UInt16") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcI4(0);
                    cursor.EmitStindI2();
                } else if (paramType.FullName is "System.Int32" or "System.UInt32" || enumType?.FullName is "System.Int32" or "System.UInt32") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcI4(0);
                    cursor.EmitStindI4();
                } else if (paramType.FullName is "System.Int64" or "System.UInt64" || enumType?.FullName is "System.Int64" or "System.UInt64") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcI8(0);
                    cursor.EmitStindI8();
                } else if (paramType.FullName is "System.IntPtr" or "System.UIntPtr" || enumType?.FullName is "System.IntPtr" or "System.UIntPtr") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcI4(0);
                    cursor.EmitConvI();
                    cursor.EmitStindI();
                } else if (paramType.FullName is "System.Single" || enumType?.FullName is "System.Single") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcR4(0.0f);
                    cursor.EmitStindR4();
                } else if (paramType.FullName is "System.Double" || enumType?.FullName is "System.Double") {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdcR8(0.0);
                    cursor.EmitStindR8();
                } else if (paramType.IsValueType) {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitInitobj(MonoModRule.Modder.Module.ImportReference(paramType));
                } else {
                    cursor.EmitLdarg(param.Index);
                    cursor.EmitLdnull();
                    cursor.EmitStindRef();
                }
            }

            // Insert 'return default;'
            if (returnType.FullName == "System.Void") {
                cursor.EmitRet();
            } else if (returnType.IsPrimitive || returnType.IsEnum) {
                cursor.EmitLdcI4(0);
                cursor.EmitRet();
            } else if (!returnType.IsValueType) {
                cursor.EmitLdnull();
                cursor.EmitRet();
            } else {
                throw new Exception($"Unsupported return type '{returnType.FullName}' of method '{method.FullName}' to be stubbed");
            }

            return;

            // Adapted from Mono.Cecil.Rocks.TypeDefinitionsRock.GetEnumUnderlyingType
            static TypeReference GetEnumUnderlyingType(TypeDefinition enumType) {
                return enumType.Fields.First(f => !f.IsStatic).FieldType;
            }
        }

        public static void ForceNoInlining(MethodDefinition method, CustomAttribute attrib) {
            method.NoInlining = true;
        }
        
        public static void ForceAggressiveInlining(ICustomAttributeProvider provider, CustomAttribute attrib) {
            switch (provider) {
                case PropertyDefinition prop:
                    ForceAggressiveInlining(prop.GetMethod, attrib);
                    ForceAggressiveInlining(prop.SetMethod, attrib);
                    break;
                case MethodDefinition method:
                    method.NoInlining = false;
                    method.AggressiveInlining = true;
                    break;
            }

            provider?.CustomAttributes?.Remove(attrib);
        }
        
        public static void ForceSealed(ICustomAttributeProvider provider, CustomAttribute attrib) {
            switch (provider) {
                case PropertyDefinition prop:
                    ForceSealed(prop.GetMethod, attrib);
                    ForceSealed(prop.SetMethod, attrib);
                    break;
                case MethodDefinition method:
                    method.IsFinal = true;
                    break;
            }
            
            provider?.CustomAttributes?.Remove(attrib);
        }

        /// <summary>
        /// Fix ILSpy unable to decompile enumerator after MonoMod patching<br />
        /// (<code>yield-return decompiler failed: Unexpected instruction in Iterator.Dispose()</code>)
        /// </summary>
        public static void FixEnumeratorDecompile(TypeDefinition type) {
            foreach (MethodDefinition method in type.Methods) {
                new ILContext(method).Invoke(il => {
                    ILCursor cursor = new ILCursor(il);
                    while (cursor.TryGotoNext(instr => instr.MatchCallvirt(out MethodReference m) &&
                        (m.Name is "System.Collections.IEnumerable.GetEnumerator" or "System.IDisposable.Dispose" ||
                            m.Name.StartsWith("<>m__Finally")))
                    ) {
                        cursor.Next.OpCode = OpCodes.Call;
                    }
                });
            }
        }
#endregion

        private sealed class RedirectedPdbWriterProvider : ISymbolWriterProvider {
            public readonly string SymbolDir;
            public readonly ISymbolWriterProvider InnerProvider;

            public RedirectedPdbWriterProvider(string symbolDir, ISymbolWriterProvider innerProv) {
                SymbolDir = symbolDir;
                InnerProvider = innerProv;
            }

            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, string fileName) => new RedirectedPdbWriter(Path.GetDirectoryName(fileName), SymbolDir, InnerProvider.GetSymbolWriter(module, fileName));
            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, Stream symbolStream) {
                if (symbolStream is FileStream fileStream)
                    return new RedirectedPdbWriter(Path.GetDirectoryName(fileStream.Name), SymbolDir, InnerProvider.GetSymbolWriter(module, symbolStream));
                else
                    return InnerProvider.GetSymbolWriter(module, symbolStream);
            }

            private class RedirectedPdbWriter : ISymbolWriter {
                public readonly byte[] OldSymbolDirData, NewSymbolDirData;
                public readonly ISymbolWriter InnerWriter;

                public RedirectedPdbWriter(string oldSymbolDir, string newSymbolDir, ISymbolWriter innerWriter) {
                    OldSymbolDirData = Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(oldSymbolDir));
                    NewSymbolDirData = Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(newSymbolDir));
                    InnerWriter = innerWriter;
                }

                public void Dispose() => InnerWriter.Dispose();

                public void Write() => InnerWriter.Write();
                public void Write(MethodDebugInformation info) => InnerWriter.Write(info);
                public void Write(ICustomDebugInformationProvider provider) => InnerWriter.Write(provider);

                public ISymbolReaderProvider GetReaderProvider() => InnerWriter.GetReaderProvider();

                public ImageDebugHeader GetDebugHeader() {
                    ImageDebugHeader header = InnerWriter.GetDebugHeader();

                    // Patch the PDB path in the CodeView debug header entry
                    for (int i = 0; i < header.Entries.Length; i++) {
                        ImageDebugHeaderEntry codeView = header.Entries[i];
                        if (codeView.Directory.Type != ImageDebugType.CodeView)
                            continue;

                        const int PathOffset = 24;

                        byte[] oldData = codeView.Data;
                        if (oldData.Length < PathOffset || !(oldData[0] == 'R' && oldData[1] == 'S' && oldData[2] == 'D' && oldData[3] == 'S') || !oldData.AsSpan(PathOffset).StartsWith(OldSymbolDirData))
                            continue;

                        byte[] patchedData = new byte[oldData.Length - OldSymbolDirData.Length + NewSymbolDirData.Length];
                        oldData.AsSpan(0, PathOffset).CopyTo(patchedData.AsSpan(0, PathOffset));
                        NewSymbolDirData.AsSpan().CopyTo(patchedData.AsSpan(PathOffset, NewSymbolDirData.Length));
                        oldData.AsSpan(PathOffset + OldSymbolDirData.Length).CopyTo(patchedData.AsSpan(PathOffset + NewSymbolDirData.Length));

                        header.Entries[i] = new ImageDebugHeaderEntry(codeView.Directory with { SizeOfData = patchedData.Length }, patchedData);
                    }

                    return header;
                }
            }
        }

    }
}
