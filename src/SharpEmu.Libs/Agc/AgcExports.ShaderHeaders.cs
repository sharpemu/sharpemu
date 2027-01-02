// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    private static readonly ConditionalWeakTable<ICpuMemory, IShaderFrontend> _shaderFrontends = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, IShaderFrontend> _shaderFrontendsByDomain = new();

    public static void SetShaderFrontend(ICpuMemory memory, IShaderFrontend frontend)
    {
        while (memory is ICpuMemoryWrapper wrapper) memory = wrapper.Inner;
        _shaderFrontends.AddOrUpdate(memory, frontend);
        _shaderFrontendsByDomain[frontend.CacheDomain] = frontend;
    }

    internal static IShaderFrontend? ShaderFrontendForDomain(ulong domain) =>
        _shaderFrontendsByDomain.TryGetValue(domain, out var frontend) ? frontend : null;

    internal static bool IsOtherShaderFrontendVersion(ulong domain, out ulong current)
    {
        current = 0;
        if (domain == 0 || _shaderFrontendsByDomain.ContainsKey(domain)) return false;
        foreach (var pair in _shaderFrontendsByDomain)
        {
            if (!pair.Value.IsOtherVersion(domain)) continue;
            current = pair.Key;
            return true;
        }

        return false;
    }

    internal static string ShaderFrontendStamp() => string.Join('|', _shaderFrontendsByDomain
        .OrderBy(static pair => pair.Key)
        .Select(static pair => $"{pair.Key:X16}:{pair.Value.GetType().Assembly.ManifestModule.ModuleVersionId:N}"));

    private static IShaderFrontend? ShaderFrontendOf(ICpuMemory memory)
    {
        while (memory is ICpuMemoryWrapper wrapper) memory = wrapper.Inner;
        return _shaderFrontends.TryGetValue(memory, out var frontend) ? frontend : null;
    }
    // This partial exposes the shader headers the create export registered.

    internal static ShaderDescriptorSnapshot? GetShaderSnapshot(ulong codeAddress) =>
        Gpu.Pipelines.ShaderHeaderRegistry.ReadHeader(_shaderHeadersByCode, codeAddress);

    private static FusedProgramParts JoinedParts(ulong continuation, ShaderCompiler.FusedProgramDescriptor descriptor)
    {
        ShaderHeaderRegistry.NoteContinuation(continuation);
        return new FusedProgramParts(continuation, descriptor.ContinuationSizeBytes, descriptor.ContinuationScratchDwords);
    }

    internal static ShaderHeaderRegistry CreateShaderHeaderRegistry(CpuContext context) =>
        new(
            context,
            GetShaderSnapshot,
            codeAddress => ShaderCompiler.Gen5ShaderTranslator.TryGetFusedProgramDescriptor(context, codeAddress, out var descriptor) &&
                ShaderCompiler.Gen5ShaderTranslator.TryGetFusedProgramParts(context, codeAddress, out var continuation, out _)
                ? JoinedParts(continuation, descriptor)
                : null,
            ShaderFrontendOf(context.Memory));
}
