using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.RemoteClient
{
    /// <summary>
    /// What a client takes of a node's answer. A node on the network is another machine, so what it sends is held to what a node
    /// says: an answer has a length, and the words of a failure are one line of text, since they go into the log, a note and the
    /// terminal.
    /// </summary>
    internal static class NodeAnswer
    {
        /// <summary>
        /// The most bytes of one answer, counted as they come out of their compression. The longest answer is a session's state
        /// with every history of the night in it, a few megabytes.
        /// </summary>
        public const int MostBytes = 64 * 1024 * 1024;

        /// <summary>The most characters of a failure's words.</summary>
        public const int MostWords = 1000;

        /// <summary>
        /// Reads an answer's JSON; one longer than <see cref="MostBytes"/> fails as a connection that broke does
        /// (<see cref="HttpRequestException"/>), as soon as it has come that far.
        /// </summary>
        public static async Task<T?> ReadJsonAsync<T>(HttpContent content, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        {
            await content.LoadIntoBufferAsync(MostBytes, cancellationToken).ConfigureAwait(false);
            return await content.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
        }

        /// <summary><paramref name="text"/>, or its start and an ellipsis when it has more than <paramref name="most"/> characters.</summary>
        public static string Cut(string text, int most)
        {
            if (text.Length <= most)
            {
                return text;
            }
            var end = most - 1;
            return string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[end - 1]) ? end - 1 : end), "…");
        }

        /// <summary><paramref name="text"/> as one line of at most <see cref="MostWords"/>: a control character in it is a blank.</summary>
        public static string Words(string text)
        {
            var words = new StringBuilder(Cut(text, MostWords));
            for (var i = 0; i < words.Length; i++)
            {
                if (char.IsControl(words[i]))
                {
                    words[i] = ' ';
                }
            }
            return words.ToString();
        }
    }
}
