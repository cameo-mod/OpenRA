#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenRA
{
	internal static class MiniYamlCache
	{
		internal const string CacheCategory = "MiniYaml";

		const int Magic = 0x3143594D; // MYC1
		const int MaxPayloadBytes = 64 * 1024 * 1024;
		const int MaxNodes = 1_000_000;
		const int MaxDepth = 256;
		const int MinimumNodeBytes = 20;

		static readonly UTF8Encoding StrictUtf8 = new(false, true);

		internal static MiniYamlNode[] Load(StartupCache cache, Stream stream, string name, HashSet<string> stringPool, bool isMap = false,
			Dictionary<string, MiniYamlNode[]> reuse = null)
		{
			ArgumentNullException.ThrowIfNull(stream);

			using (stream)
			{
				var length = cache is { Enabled: true } ? CacheableSize(stream) : -1;
				if (length < 0)
					return MiniYaml.FromStream(stream, name, stringPool: stringPool).ToArray();

				// Keep memory bounded even if an archive reports an incorrect length.
				var start = stream.Position;
				var source = new byte[length];
				if (stream.ReadAtLeast(source, length, throwOnEndOfStream: false) != length || stream.ReadByte() != -1)
				{
					stream.Position = start;
					return MiniYaml.FromStream(stream, name, stringPool: stringPool).ToArray();
				}

				var key = CacheKey(name, source);
				if (reuse != null && reuse.TryGetValue(key, out var existing))
					return existing;

				var cached = cache.Read(key);
				if (cached != null && TryDeserialize(cached, name, stringPool, out var nodes))
				{
					cache.RecordYaml(isMap, true);
					if (reuse != null)
						reuse[key] = nodes;
					return nodes;
				}

				cache.RecordYaml(isMap, false);
				using var snapshot = new MemoryStream(source, writable: false);
				var parsed = MiniYaml.FromStream(snapshot, name, stringPool: stringPool).ToArray();
				if (TrySerialize(parsed, out var payload))
					cache.Write(key, payload);

				if (reuse != null)
					reuse[key] = parsed;
				return parsed;
			}
		}

		static int CacheableSize(Stream stream)
		{
			if (!stream.CanSeek)
				return -1;

			try
			{
				var length = stream.Length - stream.Position;
				return length is > 0 and <= 8 * 1024 * 1024 ? (int)length : -1;
			}
			catch (Exception ex) when (ex is IOException or NotSupportedException)
			{
				return -1;
			}
		}

		internal static string CacheKey(string name, ReadOnlySpan<byte> source)
		{
			// Distinguish a null name from every possible non-null name, including the empty string.
			var identity = name == null ? "0" : "1" + name;
			return StartupCache.Key(CacheCategory, identity, source);
		}

		internal static bool TrySerialize(MiniYamlNode[] nodes, out byte[] payload)
		{
			payload = null;
			if (nodes == null || nodes.Length > MaxNodes)
				return false;

			using var output = new MemoryStream();
			WriteInt32(output, Magic);
			WriteInt32(output, nodes.Length);
			try
			{
				var totalNodes = 0;
				if (!WriteNodes(output, nodes, 0, ref totalNodes))
					return false;

				payload = output.ToArray();
				return true;
			}
			catch (EncoderFallbackException)
			{
				return false;
			}
		}

		internal static bool TryDeserialize(ReadOnlySpan<byte> payload, string name, HashSet<string> stringPool, out MiniYamlNode[] nodes)
		{
			nodes = null;
			if (payload.Length > MaxPayloadBytes)
				return false;

			try
			{
				var validation = new PayloadReader(payload);
				if (!validation.TryReadInt32(out var magic) || magic != Magic ||
					!validation.TryReadInt32(out var rootCount))
					return false;

				var totalNodes = 0;
				if (!ValidateNodes(ref validation, rootCount, 0, ref totalNodes) || !validation.AtEnd)
					return false;

				var reader = new PayloadReader(payload);
				reader.TryReadInt32(out _);
				reader.TryReadInt32(out _);
				nodes = ReadNodes(ref reader, rootCount, name, stringPool ?? []);
				return reader.AtEnd;
			}
			catch (DecoderFallbackException)
			{
				return false;
			}
		}

		static bool WriteNodes(MemoryStream output, IReadOnlyList<MiniYamlNode> nodes, int depth, ref int totalNodes)
		{
			if (depth > MaxDepth || nodes.Count > MaxNodes - totalNodes)
				return false;

			foreach (var node in nodes)
			{
				if (node == null || node.Value == null || ++totalNodes > MaxNodes ||
					!WriteString(output, node.Key) ||
					!WriteString(output, node.Value.Value) ||
					!WriteString(output, node.Comment))
					return false;

				var children = node.Value.Nodes;
				if (output.Length > MaxPayloadBytes - 2L * sizeof(int))
					return false;

				WriteInt32(output, node.Location.Line);
				WriteInt32(output, children.Length);
				if (!WriteNodes(output, children, depth + 1, ref totalNodes))
					return false;
			}

			return true;
		}

		static bool WriteString(MemoryStream output, string value)
		{
			if (value == null)
			{
				if (output.Length > MaxPayloadBytes - sizeof(int))
					return false;

				WriteInt32(output, -1);
				return true;
			}

			var byteCount = StrictUtf8.GetByteCount(value);
			if (byteCount > MaxPayloadBytes || output.Length > MaxPayloadBytes - 4L - byteCount)
				return false;

			WriteInt32(output, byteCount);
			if (byteCount > 0)
				output.Write(StrictUtf8.GetBytes(value));

			return true;
		}

		static bool ValidateNodes(ref PayloadReader reader, int count, int depth, ref int totalNodes)
		{
			if (count < 0 || count > MaxNodes - totalNodes || depth > MaxDepth || count > reader.Remaining / MinimumNodeBytes)
				return false;

			totalNodes += count;
			for (var i = 0; i < count; i++)
			{
				if (!reader.TrySkipString() || !reader.TrySkipString() || !reader.TrySkipString() ||
					!reader.TryReadInt32(out var line) || line < 1 ||
					!reader.TryReadInt32(out var childCount) ||
					!ValidateNodes(ref reader, childCount, depth + 1, ref totalNodes))
					return false;
			}

			return true;
		}

		static MiniYamlNode[] ReadNodes(ref PayloadReader reader, int count, string name, HashSet<string> stringPool)
		{
			var nodes = new MiniYamlNode[count];
			for (var i = 0; i < count; i++)
			{
				reader.TryReadString(stringPool, out var key);
				reader.TryReadString(stringPool, out var value);
				reader.TryReadString(stringPool, out var comment);
				reader.TryReadInt32(out var line);
				reader.TryReadInt32(out var childCount);
				var children = ReadNodes(ref reader, childCount, name, stringPool);
				nodes[i] = new MiniYamlNode(key, new MiniYaml(value, children), comment, new MiniYamlNode.SourceLocation(name, line));
			}

			return nodes;
		}

		static void WriteInt32(Stream output, int value)
		{
			Span<byte> bytes = stackalloc byte[sizeof(int)];
			BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
			output.Write(bytes);
		}

		ref struct PayloadReader(ReadOnlySpan<byte> payload)
		{
			readonly ReadOnlySpan<byte> payload = payload;
			int position;

			public readonly bool AtEnd => position == payload.Length;
			public readonly int Remaining => payload.Length - position;

			public bool TryReadInt32(out int value)
			{
				value = 0;
				if (Remaining < sizeof(int))
					return false;

				value = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(position, sizeof(int)));
				position += sizeof(int);
				return true;
			}

			public bool TrySkipString()
			{
				if (!TryReadInt32(out var length))
					return false;

				if (length == -1)
					return true;

				if (length < 0 || length > MaxPayloadBytes || length > Remaining)
					return false;

				StrictUtf8.GetCharCount(payload.Slice(position, length));
				position += length;
				return true;
			}

			public bool TryReadString(HashSet<string> stringPool, out string value)
			{
				value = null;
				if (!TryReadInt32(out var length))
					return false;

				if (length == -1)
					return true;

				if (length < 0 || length > MaxPayloadBytes || length > Remaining)
					return false;

				var decoded = StrictUtf8.GetString(payload.Slice(position, length));
				position += length;
				if (!stringPool.TryGetValue(decoded, out value))
				{
					stringPool.Add(decoded);
					value = decoded;
				}

				return true;
			}
		}
	}
}
