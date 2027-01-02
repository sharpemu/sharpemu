// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Agc;

// At the command position, publish the ranges written by descriptors that can be
// evaluated with clean reads. A worker must find those same ranges before recording.
public static partial class AgcExports
{
    internal sealed class HeldWriterTemplates
    {
        // What the program resolution reads besides user data and descriptor memory.
        internal readonly record struct Inputs(long Registrations, long FrontendVersion, uint Stages, int StartInstanceUserData, int BaseVertexUserData,
            (ulong Mapping, bool PixelActive, bool DepthBound) Targets);

        // A written storage image: its index, and the plan's image (R128, mip mode).
        internal sealed record ImageWrite(int Index, ImageResource Planned)
        {
            // Command thread only. The request depends on this binding's immutable shape and
            // descriptor. Evaluator results own their arrays. Never borrow a pooled snapshot.
            internal uint[]? LastWords;
            internal PendingMark LastMark;
        }

        // The sources of the written buffers, in buffer order, then of the written storage images, in image order: MarkStageWrites'.
        internal sealed record StageWrites(ShaderResourcePlan Plan, ShaderProgramInfo Program, ulong ShaderBase, int UserDataCount, uint[] Sources,
            BufferResource[] Buffers, ImageWrite[] Images);

        internal sealed class Template(Inputs inputs, StageWrites? vertex, StageWrites? pixel, bool supported)
        {
            public readonly Inputs Inputs = inputs;
            public readonly StageWrites? Vertex = vertex, Pixel = pixel;
            public readonly bool Supported = supported;
            // Command thread only. A refusal can only select the ordinary inline path.
            public int ReadMisses, RetryAfter;
            // A worker found other writes than the published ones: the pair stays inline until shaders are registered again.
            public volatile bool Stale;
        }

        private readonly Dictionary<(ulong, ulong), Template> _templates = new();
        // The specialized image a storage image's texture request was built with in an inline resolve, by plan, image, descriptor type
        // and format: the specialization derives everything ImageRequestBuilders.ShapeOf reads from those two fields.
        private readonly Dictionary<(ShaderResourcePlan, int, uint, uint), ImageResource> _imageShapes = new();
        private readonly GuestWordReader _read;
        private readonly ResidentGuestBytesReader? _resident;
        private readonly Func<ulong, ulong, bool>? _isRangeMapped;
        private bool _refused;

        // The clean reader refuses a word a pending GPU write, GPU-dirty bytes or a held-back publication may change.
        public HeldWriterTemplates(GuestWordReader cleanRead, Func<ulong, ulong, bool>? isRangeMapped, ResidentGuestBytesReader? resident = null)
        {
            _read = (ulong address, out uint word) =>
            {
                if (cleanRead(address, out word)) return true;
                _refused = true;
                return false;
            };
            _isRangeMapped = isRangeMapped;
            _resident = resident;
        }

        // The user data words each stage's resolve reads: the declared count, else the registers the guest wrote.
        private static ReadOnlySpan<uint> Words(UserScalarRegisters registers, uint declared) =>
            registers.ValueSpan((int)Math.Min(declared != 0 ? declared : registers.Count, (uint)UserScalarRegisters.Capacity));

        public void Learn((ulong, ulong) pair, in Inputs inputs, ResolvedDraw record)
        {
            if (_templates.TryGetValue(pair, out var known) && known.Stale && known.Inputs.Registrations == inputs.Registrations) return;
            // Relearn from the last inline draw before retrying. Never carry a mark across the gap.
            var previous = known?.Inputs == inputs ? known : null;
            if (previous is { RetryAfter: > 0 }) return;
            StageWrites? vertex = null, pixel = null;
            var supported = false;
            if (record.State.Programs is { Tessellation: null, MeshInput: null } programs)
            {
                supported = TryPlan(programs.VertexInput.Stage, out vertex) &&
                    (!record.State.PixelActive || TryPlan(programs.PixelInput.Stage, out pixel));
            }
            _templates[pair] = new Template(inputs, vertex, pixel, supported) { ReadMisses = previous?.ReadMisses ?? 0 };
        }

        private bool TryPlan(in ShaderStageResources stage, out StageWrites? writes)
        {
            writes = null;
            if (stage.Program is not { } program) return true;
            if (program.IsLinked || program.CallRecordCallees.Count != 0 || stage.CallRecordRanges is not null || stage.CallTargets is { Length: > 0 } ||
                program.WritesDeviceAddresses || stage.Resources.DeviceAddressRanges.Any(static range => range.Written)) return false;
            var plan = program.Plan;
            var planned = plan is not null && plan.ResourceBranches.Count == 0 && plan.BufferCandidateTables.Count == 0 && plan.DeviceRecordCounts is null &&
                program.Buffers.Length == plan.Info.Buffers.Count;
            List<uint>? sources = null;
            List<BufferResource> buffers = [];
            for (var index = 0; index < program.Buffers.Length; index++)
            {
                if (!program.Buffers[index].Written) continue;
                if (!planned || plan!.DescriptorSources[(int)plan.Info.Buffers[index].Source] is not { DwordCount: 4, IndirectImage: null, Heap: null, CallRecord: null })
                    return false;

                buffers.Add(plan.Info.Buffers[index]);
                (sources ??= []).Add(plan.Info.Buffers[index].Source);
            }

            List<ImageWrite>? images = null;
            for (var index = 0; index < program.Images.Length; index++)
            {
                if (program.Images[index] is not { Written: true, Class: Gpu.Rendering.ImageResourceClass.Storage }) continue;
                if (!planned || index >= plan!.Info.Images.Count ||
                    plan.DescriptorSources[(int)plan.Info.Images[index].Source] is not
                        { IndirectImage: null, Heap: null, CallRecord: null, DwordCount: 4 or 8 } ||
                    plan.NormalizeImageDescriptor is not null || program.Frontend is not null ||
                    program.Resources?.Info.Images is not { } shapes || index >= shapes.Count || index >= stage.Resources.Images.Length)
                    return false;

                var image = plan!.Info.Images[index];
                if (stage.Resources.Images[index] is { Length: >= 4 } words && ResourceMaterializer.ValidImageDescriptor(words, image.R128) &&
                    new TextureDescriptorWords(words).BaseAddress != 0)
                {
                    _imageShapes[(plan, index, GuestImageFormat.ImageTypeOf(words), GuestImageFormat.FormatOf(words))] = program.Resources!.Info.Images[index];
                }

                (images ??= []).Add(new ImageWrite(index, image));
                (sources ??= []).Add(image.Source);
            }

            if (sources is not null)
                writes = new StageWrites(plan!, program, stage.ShaderBase, (int)program.UserDataCount, [.. sources], [.. buffers], images is null ? [] : [.. images]);
            return true;
        }

        public PendingMark[]? Predict((ulong, ulong) pair, in Inputs inputs, RegisterBanks banks, out Template? template)
        {
            if (!_templates.TryGetValue(pair, out template) || !template.Supported || template.Stale || template.Inputs != inputs) return null;
            if (template.RetryAfter > 0)
            {
                template.RetryAfter--;
                return null;
            }

            _refused = false;
            var marks = new List<PendingMark>(2);
            if (Evaluate(template.Vertex, Words(banks.Shader.Vertex.GeometryUserScalars, banks.Shader.Vertex.GeometryResource2.UserScalarCount), marks) &&
                Evaluate(template.Pixel, Words(banks.Shader.Pixel.UserScalars, banks.Shader.Pixel.Resource2.UserScalarCount), marks))
            {
                template.ReadMisses = 0;
                return [.. marks];
            }

            // One refusal can be transient. After successive clean-read failures, run 3, 7,
            // then at most 15 draws inline before probing this pair again with fresh reads.
            template.ReadMisses = _refused ? Math.Min(4, template.ReadMisses + 1) : 0;
            if (template.ReadMisses >= 2) template.RetryAfter = (1 << template.ReadMisses) - 1;
            return null;
        }

        // As the materialization does: the evaluated words, the plan's buffer normalizer, a buffer descriptor of another type and an
        // invalid image descriptor cleared; then the ranges MarkStageWrites marks. A read the clean reader refuses, words the
        // materialization or the texture request builder would refuse, or an image type and format no inline resolve has built a
        // request for, leave the draw inline.
        private bool Evaluate(StageWrites? stage, ReadOnlySpan<uint> userData, List<PendingMark> into)
        {
            if (stage is null) return true;
            if (userData.Length != stage.UserDataCount) return false;
            var inputs = new ResourceRuntimeInputs
            {
                UserData = userData.ToArray(), ShaderBase = stage.ShaderBase, ReadMemory = _read, ReadCleanMemory = _read, ReadsClean = true,
                // Prefetch only this stage's written sources. ReadsClean forces ownership checks
                // for the entire run. A refused run falls back to the same clean word reader.
                ReadResidentMemory = _resident, IsRangeMapped = _isRangeMapped,
            };
            if (!RuntimeValueEvaluator.EvaluateSources(stage.Plan, stage.Sources, inputs, [], evaluateTable: false, out var results, out _))
                return false;

            for (var index = 0; index < results.Count; index++)
            {
                if (index >= stage.Buffers.Length)
                {
                    if (!MarkImage(stage, stage.Images[index - stage.Buffers.Length], results[index].Dwords, into)) return false;
                    continue;
                }

                var words = stage.Plan.NormalizeBufferDescriptor is { } normalize ? normalize(results[index].Dwords) : results[index].Dwords;
                var descriptor = words.Length == 4 ? BufferDescriptorWords.From(words) : default;
                if (words.Length != 4 || descriptor.Reach(stage.Buffers[index]) is not { } footprint)
                    return false;

                if (words[3] >> 30 == 0 && descriptor.Address != 0 && footprint != 0)
                    into.Add(new PendingMark(descriptor.Address, footprint, PendingWriteKind.Buffer));
            }

            return true;
        }

        // A storage image's mark, as MarkStageWrites makes it from the snapshot's words and the program's specialized image.
        private bool MarkImage(StageWrites stage, ImageWrite image, uint[] words, List<PendingMark> into)
        {
            if (image.LastWords is { } last && words.AsSpan().SequenceEqual(last))
            {
                into.Add(image.LastMark);
                return true;
            }

            if (!ResourceMaterializer.ValidImageDescriptor(words, image.Planned.R128) || new TextureDescriptorWords(words).BaseAddress == 0) return true;
            if (!_imageShapes.TryGetValue((stage.Plan, image.Index, GuestImageFormat.ImageTypeOf(words), GuestImageFormat.FormatOf(words)), out var shape))
                return false;

            try
            {
                using var rejecting = ImageRequestBuilders.RejectInvalidDescriptors();
                if (ResourceMaterializer.StorageMipCount(image.Planned, words) == 0) throw new TextureDescriptorRejectedException("mip range");
                if (RenderExecutor.TryGetImageData(stage.Program, shape, words, image.Index, out var data))
                {
                    image.LastWords = words;
                    image.LastMark = new PendingMark(data.Address, data.Size, PendingWriteKind.Image);
                    into.Add(image.LastMark);
                }
                return true;
            }
            catch (TextureDescriptorRejectedException)
            {
                return false;
            }
        }
    }

    internal sealed partial class CommandStreamTranslation
    {
        private HeldWriterTemplates? _heldWriters;
        private RegisterBanks? _learningBanks;

        private HeldWriterTemplates HeldWriters =>
            _heldWriters ??= new HeldWriterTemplates(((IShaderPipelineHost)_host).TryReadCleanGuestWord, _context.Memory.CanRead,
                ((IShaderPipelineHost)_host).TryReadResidentGuestBytes);

        private HeldWriterTemplates.Inputs HeldWriterInputs(RegisterBanks banks, int startInstance, int baseVertex) =>
            new(ShaderHeaderRegistry.Registrations, _pipelines?.FrontendImageVersion ?? 0, banks.Context.ShaderStages, startInstance, baseVertex,
                _executor!.ProgramTargets(banks));

        internal static void ConfirmHeldWriter(RenderExecutor executor, List<PendingMark> scratch, RecordPool pool, DeferredDraw work)
        {
            if (work.Record is not { } record || work.SerialReason is not null || work.Failure is not null) return;
            scratch.Clear();
            executor.CollectDrawStageWrites(record, scratch);
            if (CollectionsMarshal.AsSpan(scratch).SequenceEqual(work.PredictedMarks)) return;
            if (work.PredictedFrom is { } template) template.Stale = true;
            (work.Record, work.SerialReason) = (null, "shader writes changed");
            pool.Return(record);
        }
    }
}
