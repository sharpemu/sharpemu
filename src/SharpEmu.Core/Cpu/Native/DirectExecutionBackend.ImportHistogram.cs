// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SharpEmu.Core.Cpu.Native;

public sealed partial class DirectExecutionBackend
{
	private const int ImportHistogramWindowSeconds = 5;
	private const int ImportHistogramTopEntries = 24;

	private static readonly bool _logImportHistogram =
		string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_IMPORT_HISTOGRAM"), "1", StringComparison.Ordinal);

	private const int ImportHistogramCodeEntries = 8;
	private const int ImportHistogramCodeBefore = 192;
	private const int ImportHistogramCodeAfter = 64;
	private const int ImportHistogramCodeLineBytes = 32;

	private static readonly List<ImportHistogramHolder> _importHistogramHolders = new();
	private static readonly HashSet<ulong> _importHistogramCodeDumped = new();

	[ThreadStatic]
	private static ImportHistogramHolder? _threadImportHistogram;

	private sealed class ImportHistogramEntry
	{
		public long Count;
		public ulong Rdi;
		public ulong Rsi;
		public ulong Rdx;
		public ulong Rcx;
		public ulong Result;
		public bool ResultValid;
	}

	private sealed class ImportHistogramHolder
	{
		public ImportHistogramHolder(string label)
		{
			Label = label;
		}

		public string Label { get; }

		// Written only by the owning thread; the dumper swaps it out atomically.
		public Dictionary<(string Nid, ulong Ret), ImportHistogramEntry> Counts = new();

		// The entry of the import currently in flight on the owning thread.
		public ImportHistogramEntry? InFlight;
	}

	private static void RecordImportHistogram(string nid, ulong returnRip, ulong rdi, ulong rsi, ulong rdx, ulong rcx)
	{
		var holder = _threadImportHistogram;
		if (holder is null)
		{
			var state = _activeGuestThreadState;
			var label = state is null ? "main" : $"{state.Name}#0x{state.ThreadHandle:X}";
			holder = new ImportHistogramHolder(label);
			lock (_importHistogramHolders)
			{
				_importHistogramHolders.Add(holder);
			}
			_threadImportHistogram = holder;
		}

		var counts = holder.Counts;
		var key = (nid, returnRip);
		if (!counts.TryGetValue(key, out var entry))
		{
			entry = new ImportHistogramEntry();
			counts[key] = entry;
		}

		entry.Count++;
		entry.Rdi = rdi;
		entry.Rsi = rsi;
		entry.Rdx = rdx;
		entry.Rcx = rcx;
		// Keep the previous completed result until this call completes, so an entry
		// sampled mid-call still shows what the guest last received.
		holder.InFlight = entry;
	}

	private static void CompleteImportHistogram(ulong rax)
	{
		var holder = _threadImportHistogram;
		var entry = holder?.InFlight;
		if (entry is null)
		{
			return;
		}

		entry.Result = rax;
		entry.ResultValid = true;
		holder!.InFlight = null;
	}

	private void DumpImportHistogramCode(ulong returnRip)
	{
		lock (_importHistogramCodeDumped)
		{
			if (!_importHistogramCodeDumped.Add(returnRip))
			{
				return;
			}
		}

		var baseAddress = returnRip >= ImportHistogramCodeBefore ? returnRip - ImportHistogramCodeBefore : 0;
		var length = ImportHistogramCodeBefore + ImportHistogramCodeAfter;
		for (var offset = 0; offset < length; offset += ImportHistogramCodeLineBytes)
		{
			var lineAddress = baseAddress + (ulong)offset;
			var line = new byte[ImportHistogramCodeLineBytes];
			if (!TryReadGuestOrHostBytes(lineAddress, line))
			{
				Console.Error.WriteLine(
					$"[LOADER][INFO] import_hist_code ret=0x{returnRip:X16} base=0x{lineAddress:X16} bytes=<unreadable>");
				continue;
			}

			Console.Error.WriteLine(
				$"[LOADER][INFO] import_hist_code ret=0x{returnRip:X16} base=0x{lineAddress:X16} bytes={Convert.ToHexString(line)}");
		}
	}

	private void DumpImportHistogramWindow()
	{
		ImportHistogramHolder[] holders;
		lock (_importHistogramHolders)
		{
			holders = _importHistogramHolders.ToArray();
		}

		foreach (var holder in holders)
		{
			var counts = Interlocked.Exchange(ref holder.Counts, new Dictionary<(string Nid, ulong Ret), ImportHistogramEntry>());
			// The owner may still be mid-update on the swapped dictionary; a torn read only costs this window.
			KeyValuePair<(string Nid, ulong Ret), ImportHistogramEntry>[] entries;
			try
			{
				entries = counts.ToArray();
			}
			catch (InvalidOperationException)
			{
				entries = Array.Empty<KeyValuePair<(string Nid, ulong Ret), ImportHistogramEntry>>();
			}

			long total = 0;
			foreach (var entry in entries)
			{
				total += entry.Value.Count;
			}

			Console.Error.WriteLine(
				$"[LOADER][INFO] import_hist window={ImportHistogramWindowSeconds}s thread='{holder.Label}' total={total} distinct={entries.Length}");
			var rank = 0;
			foreach (var entry in entries.OrderByDescending(static e => e.Value.Count).Take(ImportHistogramTopEntries))
			{
				var nid = entry.Key.Nid;
				var data = entry.Value;
				var name = _moduleManager.TryGetExport(nid, out var export)
					? $"{export.LibraryName}:{export.Name}"
					: nid;
				var result = data.ResultValid ? $"0x{data.Result:X16}" : "?";
				Console.Error.WriteLine(
					$"[LOADER][INFO] import_hist   thread='{holder.Label}' count={data.Count} nid={nid} name={name} " +
					$"ret=0x{entry.Key.Ret:X16} rdi=0x{data.Rdi:X16} rsi=0x{data.Rsi:X16} " +
					$"rdx=0x{data.Rdx:X16} rcx=0x{data.Rcx:X16} result={result}");
				if (rank++ < ImportHistogramCodeEntries)
				{
					DumpImportHistogramCode(entry.Key.Ret);
				}
			}
		}
	}
}
