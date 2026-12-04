using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// How <see cref="CachedDatabentoClient"/> downloads records.
    /// What is saved is the same either way, Databento's DBN records, so it can be changed at any time.
    /// </summary>
    public enum DatabentoTransport
    {
        /// <summary>
        /// JSON records, through <see cref="DatabentoJsonClient"/>, converted to DBN records before they are saved.
        /// Obsolete: DBN serves the same records, faster and with no conversion, and this transport is to be removed in a later major version.
        /// </summary>
        [Obsolete("Use DatabentoTransport.Dbn, the default, which serves the same records. The JSON transport is to be removed in a later major version.")]
        Json = 0,

        /// <summary>
        /// DBN records, through <see cref="DatabentoClient"/>, saved as they came. The default.
        /// </summary>
        Dbn = 1,
    }
}
