// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Pipelines;

// SHARPEMU_TRANSLATION_CACHE=0 turns it off. Each game keeps the programs it translated on disk, so a later session
// takes a program's SPIR-V from disk instead of translating it again. An entry holds the translator's output for its
// request as it is (the backend wraps Gen5SpirvTranslator's SPIR-V and input mask, Store writes both unchanged), so the
// key is what decides that output and nothing else: the translator (Translator), the backend that keeps the entries,
// the SHARPEMU_ variables the translator reads (KeyedVariables), and the request: the translated program's
// instructions, every request field (pipeline state, specialization, binding layout, memory plan, the device features
// the translation may use) and the program cache key with its static state. A build that changes only runtime code,
// and a switch the translator never reads, keep their entries; any change of what decides them misses, and never
// serves another program.
internal static class TranslationDiskCache
{
    private const int Version = 1;
    private const string Extension = ".spvc";
    private const int MaxEntryBytes = 64 * 1024 * 1024;
    // 8 GiB per game, trimmed by last use: a game's opening alone can keep hundreds of megabytes of live translations
    // and play keeps adding programs, so a small cap would soon evict what a replay of the early game needs.
    private const long MaxCacheBytes = 8L * 1024 * 1024 * 1024;
    // Each translator keeps its entries in its own folder (no key of one translator can hit in another). A game folder
    // keeps the translators used last (two used in turn, or a rollback) and deletes the rest, so a new translator leaves
    // no dead entries under the cap.
    private const int KeptBuilds = 2;
    private const long TrimTargetBytes = MaxCacheBytes / 10 * 9;
    private static readonly string Mode = Environment.GetEnvironmentVariable("SHARPEMU_TRANSLATION_CACHE") ?? "1";
    public static readonly bool Enabled = Mode == "1";
    private static readonly JsonSerializerOptions Json = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 64,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };
    // Every request field but the program (written instruction by instruction).
    private static readonly PropertyInfo[] RequestProperties = typeof(ShaderCompileRequest)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(static property => property.GetIndexParameters().Length == 0 &&
            property.Name != nameof(ShaderCompileRequest.Program))
        .OrderBy(static property => property.Name, StringComparer.Ordinal)
        .ToArray();
    // The code that decides an entry: the module version ids the compiler derives from the content of the two assemblies
    // that plan and translate (SharpEmu.ShaderCompiler and SharpEmu.ShaderCompiler.Vulkan build without a commit or CI
    // stamp, so an unchanged translator keeps them in every build), and the runtime they run on.
    internal static readonly string[] Translator =
    [
        typeof(ShaderCompileRequest).Module.ModuleVersionId.ToString("N"),
        typeof(SharpEmu.ShaderCompiler.Vulkan.Gen5SpirvTranslator).Module.ModuleVersionId.ToString("N"),
        Environment.Version.ToString(),
    ];
    // Translator variables that affect cached output. Other runtime variables can affect a translation through its request.
    internal static readonly string[] KeyedVariables =
    [
        "SHARPEMU_BOUNDED_BDA",
        "SHARPEMU_BRANCHES_WITH_WRITES",
        "SHARPEMU_CAPTURE_PIXEL_EXEC_PCS",
        "SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS",
        "SHARPEMU_CAPTURE_PIXEL_IMAGE_PC",
        "SHARPEMU_CAPTURE_PIXEL_IMAGE_VGPR_BASE",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_DEST_BASE",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_IGNORE_EXEC",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_PC",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_POINTS",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_SOURCES",
        "SHARPEMU_COMPACT_MEMORY_ACCESS_THRESHOLD",
        "SHARPEMU_COMPILED_BRANCHES",
        "SHARPEMU_COMPILED_LARGE_RANGES",
        "SHARPEMU_COMPILED_RANGES",
        "SHARPEMU_DEFERRED_EXEC_GUARDS",
        "SHARPEMU_DEVICE_RECORD_COUNTS",
        "SHARPEMU_EXEC_GUARD_ELISION",
        "SHARPEMU_EXEC_SELECT_ELIMINATION",
        "SHARPEMU_FORCE_PACKED_EXPORT_ONE",
        "SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS",
        "SHARPEMU_FORCE_PIXEL_EXPORT_PACK_VGPR_BASE",
        "SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_ADDRESS",
        "SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_BASE",
        "SHARPEMU_FORCE_PIXEL_MAGENTA",
        "SHARPEMU_GATHER_COMPARE_LOD",
        "SHARPEMU_GPU_SCALAR_DATA",
        "SHARPEMU_MARK_PIXEL_PCS",
        "SHARPEMU_PS_LIVE_EXEC",
        "SHARPEMU_RUNTIME_IMAGE_SWIZZLE",
        "SHARPEMU_SHADER_MAX_STEPS",
        "SHARPEMU_SHARED_DEVICE_LOADS",
        "SHARPEMU_SHARED_DEVICE_RANGES",
        "SHARPEMU_SHARED_TRANSLATION",
        "SHARPEMU_SRT_NATIVE",
        "SHARPEMU_STATIC_READ_ORDER",
        "SHARPEMU_STRUCTURED_CF",
        "SHARPEMU_STRUCTURED_REORDER",
        "SHARPEMU_STRUCTURED_FORWARD_BLOCKS",
        "SHARPEMU_TRACE_PACKED_EXPORT",
        "SHARPEMU_TRACE_PACKED_EXPORT_ADDRESS",
        "SHARPEMU_WAVE64_HALF_MASKS",
        "SHARPEMU_WAVE64_LANE_LOCAL",
        "SHARPEMU_WAVE64_PAIRED",
        "SHARPEMU_WAVE64_PRIVATE_SPILLS",
    ];
    // S_GETPC reads the shader base from push data, so one module serves every load address, and the translator's one
    // other read of the address (ProgramAddress) makes a call's return address, which its control holds in the key,
    // relative to the program. A diagnostic that selects a shader by a configured address needs the load address in the key.
    private static readonly string[] CachedAddressSelectingVariables =
    [
        "SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS",
        "SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS",
        "SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS",
        "SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_ADDRESS",
        "SHARPEMU_TRACE_PACKED_EXPORT_ADDRESS",
    ];
    // Fixed-address diagnostics translate outside the persistent cache.
    internal static readonly string[] UncachedVariables =
    [
        "SHARPEMU_FORCE_PACKED_EXPORT_STORE_ONE",
        "SHARPEMU_FORCE_PACKED_STORE_EXEC_VALUES",
        "SHARPEMU_FORCE_TITLE_COMPARE_4D4",
        "SHARPEMU_FORCE_TITLE_COMPARE_540",
        "SHARPEMU_FORCE_TITLE_EARLY_COLOR",
        "SHARPEMU_FORCE_TITLE_EXPORT_EXEC",
        "SHARPEMU_FORCE_TITLE_SINGLE_MRT",
        "SHARPEMU_FORCE_TITLE_VERTEX_OUTPUTS_ONE",
        "SHARPEMU_TRACE_TITLE_INTERFACE",
        "SHARPEMU_TRACE_TITLE_SHADER_STATE",
    ];
    private static readonly object WriteLock = new();
    private static volatile string? _folder;
    private static volatile string? _prefix;
    private static volatile bool _addressInKey;
    private static long _countedBytes = -1;
    private static int _reportedFailure;
    private static long _loads;
    private static long _misses;
    private static long _joins;
    // The translations running now, by key (TryTranslate).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<(bool Translated, string Error)>>
        Translating = new(StringComparer.Ordinal);

    // The running game's folder, beside its pipeline cache, and the backend whose translations it keeps; null stops.
    // Entries go to this translator's folder inside it.
    public static void UseGameFolder(string? folder, string? backend) =>
        UseGameFolder(folder, backend, Translator, Environment.GetEnvironmentVariable);

    // The same with the translator and the process's variables given.
    internal static void UseGameFolder(string? folder, string? backend, IReadOnlyList<string> translator, Func<string, string?> variable)
    {
        _prefix = backend is null ? null : KeyPrefix(translator, backend, variable);
        _addressInKey = CachedAddressSelectingVariables.Any(name => variable(name) is not null);
        _countedBytes = -1;
        _folder = folder is null || backend is null || !Enabled || UncachedVariables.Any(name => variable(name) == "1")
            ? null : UseBuildFolder(folder, FolderName(translator, backend));
    }

    internal static string? Folder => _folder;

    internal static bool AddressInKey => _addressInKey;

    // Translations taken from disk, and translations the cache took part in that were not on disk.
    internal static long Loads => Interlocked.Read(ref _loads);

    internal static long Misses => Interlocked.Read(ref _misses);

    // Requests that waited for another request's translation of their key instead of translating it.
    internal static long Joins => Interlocked.Read(ref _joins);

    // What every key starts with: the cache's format, the translator, the backend and the values of the variables the
    // translator reads (an unset one kept apart from an empty one). Nothing else of the process takes part.
    internal static string KeyPrefix(IReadOnlyList<string> translator, string backend, Func<string, string?> variable) => Hash(writer =>
    {
        writer.Write(Version);
        foreach (var part in translator) writer.Write(part);
        writer.Write(backend);
        foreach (var name in KeyedVariables)
        {
            var value = variable(name);
            writer.Write(name);
            writer.Write(value is not null);
            writer.Write(value ?? "");
        }
    });

    // The folder of a translator and a backend inside a game folder; switches do not move it, so entries for every value
    // of a translator switch live side by side.
    internal static string FolderName(IReadOnlyList<string> translator, string backend) => Hash(writer =>
    {
        writer.Write(Version);
        foreach (var part in translator) writer.Write(part);
        writer.Write(backend);
    })[..16];

    private static string Hash(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            write(writer);
        }

        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    // This translator's folder, marked as used now. Other translators' folders but the newest KeptBuilds - 1 are deleted,
    // and so are the flat entries of the first layout.
    private static string UseBuildFolder(string gameFolder, string name)
    {
        var current = Path.Combine(gameFolder, name);
        try
        {
            Directory.CreateDirectory(current);
            Directory.SetLastWriteTimeUtc(current, DateTime.UtcNow);
            var game = new DirectoryInfo(gameFolder);
            foreach (var flat in game.GetFiles("*" + Extension))
            {
                flat.Delete();
            }

            foreach (var old in game.GetDirectories().Where(directory => directory.Name != name)
                .OrderByDescending(static directory => directory.LastWriteTimeUtc).Skip(KeptBuilds - 1))
            {
                old.Delete(recursive: true);
            }
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
        }

        return current;
    }

    // The key of one translation; null while the cache is off, before a game names its folder, or when a request field
    // cannot be written (that request is translated without the cache).
    public static string? Key(ProgramKey programKey, uint userDataBase, ResourceSpecialization specialization, uint pushDataCursor,
        ShaderCompileRequest request)
    {
        if (!Enabled || _folder is null || _prefix is not { } prefix)
        {
            return null;
        }

        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var writer = new BinaryWriter(new HashStream(hash), Encoding.UTF8))
            {
                WriteKey(writer, prefix, programKey, userDataBase, specialization, pushDataCursor, request);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception error)
        {
            // A cache never fails a translation: a request it cannot write is translated without the cache.
            if (Interlocked.Exchange(ref _reportedFailure, 1) == 0)
            {
                Console.Error.WriteLine($"[PERF][TRANSLATION_CACHE] key failed: {error.GetType().Name}: {error.Message}");
            }

            return null;
        }
    }

    // The fields a key hashes. A large program's are megabytes, so Key hashes them as they are written (HashStream) and
    // serializes each JSON field as UTF-8 into a buffer its thread keeps (WriteJson) instead of buffering them: the
    // buffers made every request allocate several times its fields on the large object heap.
    internal static void WriteKey(BinaryWriter writer, string prefix, ProgramKey programKey, uint userDataBase,
        ResourceSpecialization specialization, uint pushDataCursor, ShaderCompileRequest request)
    {
        writer.Write(prefix);
        writer.Write((int)programKey.Stage);
        writer.Write(programKey.Hash);
        writer.Write(programKey.UserDataCount);
        writer.Write(programKey.CodeSize);
        writer.Write(programKey.ContinuationAddressOffset);
        writer.Write(programKey.StaticState.Length);
        foreach (var word in programKey.StaticState) writer.Write(word);
        writer.Write(userDataBase);
        writer.Write(pushDataCursor);
        WriteJson(writer, specialization, typeof(ResourceSpecialization));
        WriteProgram(writer, request.Program);
        foreach (var property in RequestProperties)
        {
            var value = property.GetValue(request);
            writer.Write(property.Name);
            if (value is null) writer.Write("null");
            else if (value is Func<uint, (uint DataFormat, uint NumberFormat)?> decode)
            {
                // The translator indexes a 7-bit format table. Key its contents, not the delegate.
                for (uint format = 0; format < 128; format++)
                {
                    if (decode(format) is not { } entry) continue;
                    writer.Write((byte)format);
                    writer.Write(entry.DataFormat);
                    writer.Write(entry.NumberFormat);
                }
                writer.Write(byte.MaxValue);
            }
            else WriteJson(writer, value, value.GetType());
        }
    }

    [ThreadStatic] private static ArrayBufferWriter<byte>? _json;

    // The bytes BinaryWriter.Write(string) writes for JsonSerializer.Serialize(value, type, Json): the UTF-8 length as a
    // 7-bit encoded int, then the UTF-8 JSON, which the serializer writes before it makes a string of it.
    internal static void WriteJson(BinaryWriter writer, object value, Type type)
    {
        var buffer = _json ??= new ArrayBufferWriter<byte>();
        buffer.ResetWrittenCount();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = Json.Encoder, Indented = Json.WriteIndented, MaxDepth = Json.MaxDepth, SkipValidation = true,
        }))
        {
            JsonSerializer.Serialize(json, value, type, Json);
        }

        writer.Write7BitEncodedInt(buffer.WrittenCount);
        writer.Write(buffer.WrittenSpan);
    }

    // A write-only stream that hashes what is written to it. BinaryWriter writes a key a few bytes at a time, so the bytes
    // are gathered into a buffer and hashed in large pieces: one hash call per field made a large program's key cost
    // milliseconds on the thread that needs the program. The digest is the same either way.
    private sealed class HashStream(IncrementalHash hash) : Stream
    {
        [ThreadStatic] private static byte[]? _spare;
        private byte[]? _buffer = Interlocked.Exchange(ref _spare, null) ?? new byte[1 << 16];
        private int _count;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
            if (_count != 0)
            {
                hash.AppendData(_buffer!, 0, _count);
                _count = 0;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var pending = _buffer ?? throw new ObjectDisposedException(nameof(HashStream));
            if (buffer.Length > pending.Length - _count)
            {
                Flush();
                if (buffer.Length >= pending.Length)
                {
                    hash.AppendData(buffer);
                    return;
                }
            }

            buffer.CopyTo(pending.AsSpan(_count));
            _count += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            var pending = _buffer ?? throw new ObjectDisposedException(nameof(HashStream));
            if (_count == pending.Length)
            {
                Flush();
            }

            pending[_count++] = value;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _buffer is { } buffer)
            {
                Flush();
                _buffer = null;
                _spare = buffer;
            }

            base.Dispose(disposing);
        }
    }

    private static void WriteProgram(BinaryWriter writer, Gen5ShaderProgram program)
    {
        writer.Write(_addressInKey ? program.Address : 0);
        writer.Write(program.IsFusedProgram);
        var functionAccesses = program.FunctionBufferAccesses.Order().ToArray();
        writer.Write(functionAccesses.Length);
        foreach (var access in functionAccesses) writer.Write(access);
        writer.Write(program.Instructions.Count);
        foreach (var instruction in program.Instructions)
        {
            writer.Write(instruction.Pc);
            writer.Write(instruction.ProgramOffset);
            writer.Write((int)instruction.Encoding);
            writer.Write(instruction.Opcode);
            writer.Write(instruction.Words.Count);
            foreach (var word in instruction.Words) writer.Write(word);
            writer.Write(instruction.Sources.Count);
            foreach (var operand in instruction.Sources)
            {
                writer.Write((int)operand.Kind);
                writer.Write(operand.Value);
            }

            writer.Write(instruction.Destinations.Count);
            foreach (var operand in instruction.Destinations)
            {
                writer.Write((int)operand.Kind);
                writer.Write(operand.Value);
            }

            // Controls are decoded records: their runtime type and every property.
            writer.Write(instruction.Control?.GetType().FullName ?? "");
            if (instruction.Control is { } control) WriteJson(writer, control, control.GetType());
            else writer.Write("");
        }
    }

    internal delegate bool Translation(out IGuestCompiledShader? compiled, out string error);

    // Translates request, or takes its program from the cache under key (null: the cache does not take part).
    public static bool TryTranslate(IGuestGpuBackend compiler, ShaderCompileRequest request, string? key,
        out IGuestCompiledShader? compiled, out string error) =>
        key is null
            ? compiler.TryCompileProgram(request, out compiled, out error)
            : TryTranslate(key, compiler, (out IGuestCompiledShader? shader, out string message) =>
                compiler.TryCompileProgram(request, out shader, out message), out compiled, out error);

    // The same with the translation given; backend rebuilds stored programs. One translation of a key runs at a time: a
    // request whose key another request is translating waits for it instead of translating the same program again, then
    // takes the stored entry like a hit (a program of its own, since a caller may own its payload). A failed translation
    // fails its waiters with the same error or exception, and its key leaves the table when the translation ends, so the
    // next request translates again. No lock is held across a translation.
    internal static bool TryTranslate(string key, IGuestGpuBackend backend, Translation translate,
        out IGuestCompiledShader? compiled, out string error)
    {
        if (TryLoadCounted(key, backend, out compiled, out error))
        {
            return true;
        }

        var flight = new TaskCompletionSource<(bool Translated, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Translating.GetOrAdd(key, flight);
        if (running != flight)
        {
            // Rethrows the exception of a translation that threw.
            var (translated, failure) = running.Task.GetAwaiter().GetResult();
            Interlocked.Increment(ref _joins);
            if (!translated)
            {
                compiled = null;
                error = failure;
                return false;
            }

            // A translation whose entry could not be stored (too large, or the disk failed) is translated again.
            return TryLoadCounted(key, backend, out compiled, out error) || TranslateAndStore(key, translate, out compiled, out error);
        }

        try
        {
            // A translation that ended after this request first looked stored its entry before it left the table.
            var translated = TryLoadCounted(key, backend, out compiled, out error) || TranslateAndStore(key, translate, out compiled, out error);
            flight.SetResult((translated, error));
            return translated;
        }
        catch (Exception exception)
        {
            flight.TrySetException(exception);
            throw;
        }
        finally
        {
            Translating.TryRemove(new KeyValuePair<string, TaskCompletionSource<(bool, string)>>(key, flight));
        }
    }

    private static bool TryLoadCounted(string key, IGuestGpuBackend backend, out IGuestCompiledShader? compiled, out string error)
    {
        error = string.Empty;
        compiled = TryLoad(key, backend);
        if (compiled is null)
        {
            return false;
        }

        Interlocked.Increment(ref _loads);
        return true;
    }

    private static bool TranslateAndStore(string key, Translation translate, out IGuestCompiledShader? compiled, out string error)
    {
        if (!translate(out compiled, out error) || compiled is null)
        {
            return false;
        }

        Interlocked.Increment(ref _misses);
        Store(key, compiled);
        return true;
    }

    // The stored program for key as the backend's shader; null on a miss or a damaged entry.
    internal static IGuestCompiledShader? TryLoad(string key, IGuestGpuBackend backend)
    {
        if (_folder is not { } folder)
        {
            return null;
        }

        try
        {
            var path = Path.Combine(folder, key + Extension);
            if (!File.Exists(path))
            {
                return null;
            }

            var file = File.ReadAllBytes(path);
            if (file.Length is <= 32 or > MaxEntryBytes ||
                !CryptographicOperations.FixedTimeEquals(file.AsSpan(0, 32), SHA256.HashData(file.AsSpan(32))))
            {
                return null;
            }

            // The entry inflates as it is read, so its payload goes straight into its own array and no buffer holds the
            // whole inflated entry (megabytes on every hit of a large program).
            using var reader = new BinaryReader(new ZLibStream(new MemoryStream(file, 32, file.Length - 32, false), CompressionMode.Decompress));
            if (reader.ReadInt32() != Version || reader.ReadString() != key)
            {
                return null;
            }

            uint? mask = reader.ReadBoolean() ? reader.ReadUInt32() : null;
            var payloadLength = Checked(reader.ReadInt32());
            var payload = reader.ReadBytes(payloadLength);
            if (payload.Length != payloadLength)
            {
                return null;
            }

            var shader = backend.CreateCachedShader(payload, mask);
            if (shader is not null)
            {
                MarkUsed(path);
            }

            return shader;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static void Store(string key, IGuestCompiledShader shader)
    {
        if (_folder is not { } folder)
        {
            return;
        }

        try
        {
            using var content = new MemoryStream();
            using (var writer = new BinaryWriter(content, Encoding.UTF8, true))
            {
                writer.Write(Version);
                writer.Write(key);
                writer.Write(shader.InputLocationMask.HasValue);
                if (shader.InputLocationMask is { } mask) writer.Write(mask);
                writer.Write(shader.Payload.Length);
                writer.Write(shader.Payload);
            }

            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(content.GetBuffer(), 0, (int)content.Length);
            }

            var bytes = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
            if (bytes.Length + 32L > MaxEntryBytes)
            {
                return;
            }

            var path = Path.Combine(folder, key + Extension);
            lock (WriteLock)
            {
                Directory.CreateDirectory(folder);
                var entryBytes = bytes.Length + 32L;
                if (_countedBytes < 0 || _countedBytes + entryBytes > MaxCacheBytes)
                {
                    _countedBytes = Trim(folder, entryBytes, MaxCacheBytes, TrimTargetBytes);
                }

                _countedBytes += entryBytes;
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        file.Write(SHA256.HashData(bytes));
                        file.Write(bytes);
                    }

                    File.Move(temporary, path, true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private static int Checked(int count) =>
        count is >= 0 and <= MaxEntryBytes ? count : throw new InvalidDataException("Translation cache entry count out of range.");

    // A hit marks its entry used: Trim drops the entries used longest ago. The day is enough for that order, and writing the
    // time opens the file once more for every shader of a start.
    private static void MarkUsed(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (File.GetLastAccessTimeUtc(path).Date != now.Date) File.SetLastAccessTimeUtc(path, now);
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
        }
    }

    // When an entry of entryBytes would take the folder past capBytes, deletes the entries used longest ago until it fits
    // within targetBytes. Returns the bytes that remain.
    internal static long Trim(string directory, long entryBytes, long capBytes, long targetBytes)
    {
        var entries = new DirectoryInfo(directory).GetFiles("*" + Extension);
        var total = entries.Sum(static entry => entry.Length);
        if (total + entryBytes <= capBytes)
        {
            return total;
        }

        foreach (var entry in entries.OrderBy(LastUse))
        {
            if (total + entryBytes <= targetBytes) break;
            total -= entry.Length;
            entry.Delete();
        }

        return total;
    }

    private static DateTime LastUse(FileInfo entry) =>
        entry.LastAccessTimeUtc > entry.LastWriteTimeUtc ? entry.LastAccessTimeUtc : entry.LastWriteTimeUtc;

    private static bool IsCacheFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or ArgumentException or OverflowException or EndOfStreamException;
}
