#nullable enable

using System;
using System.Collections.Generic;

namespace Pushee
{
    /// <summary>
    /// Every error the SDK reports. Messages never contain the device secret, the push token, the
    /// app key, an identity hash or a server response body.
    /// </summary>
    public sealed class PusheeException : Exception
    {
        public PusheeException(PusheeErrorCode code, string message, int? status = null, IReadOnlyList<string>? fields = null)
            : base(message)
        {
            Code = code;
            Status = status;
            Fields = fields ?? Array.Empty<string>();
        }

        public PusheeErrorCode Code { get; }

        /// <summary>HTTP status when the error came from the server.</summary>
        public int? Status { get; }

        /// <summary>Field names from a 422 `errors` object (never the submitted values).</summary>
        public IReadOnlyList<string> Fields { get; }
    }
}
