using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// Writes a command's report: as indented JSON with <c>--json</c>, the library's report object as it is, else as text for a person
    /// </summary>
    internal static class ReportOutput
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters =
            {
                new JsonStringEnumConverter(),
                new ExceptionMessageConverter(),
            },
        };

        /// <summary>
        /// Writes a report
        /// </summary>
        /// <param name="output">Where it goes</param>
        /// <param name="asJson">Whether it is written as JSON</param>
        /// <param name="report">The library's report</param>
        /// <param name="writeText">Writes it as text</param>
        public static void Write(TextWriter output, bool asJson, object report, Action<TextWriter> writeText)
        {
            if(asJson)
            {
                output.WriteLine(JsonSerializer.Serialize(report, report.GetType(), JsonOptions));
            }
            else
            {
                writeText(output);
            }
        }

        /// <summary>
        /// Writes a size in bytes as a person reads it
        /// </summary>
        public static string FormatBytes(long byteCount)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = byteCount;
            int unit = 0;
            while(size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }

            return unit == 0 ? Invariant($"{byteCount:N0} B") : Invariant($"{size:N1} {units[unit]}");
        }

        /// <summary>
        /// Writes an exception in a report as its type and message, not its stack and inner exceptions
        /// </summary>
        private sealed class ExceptionMessageConverter : JsonConverter<Exception>
        {
            public override bool CanConvert(Type typeToConvert)
            {
                return typeof(Exception).IsAssignableFrom(typeToConvert);
            }

            public override Exception Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                throw new NotSupportedException("Reports are only written.");
            }

            public override void Write(Utf8JsonWriter writer, Exception value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                writer.WriteString("type", value.GetType().Name);
                writer.WriteString("message", value.Message);
                writer.WriteEndObject();
            }
        }
    }
}
