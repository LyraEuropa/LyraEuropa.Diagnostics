// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.CompilerServices;
using LyraEuropa.Diagnostics;

// Moved to the Core package, which answers the API in the process too: a host built before still finds it here.
[assembly: TypeForwardedTo(typeof(LyraLogsApiOptions))]
[assembly: InternalsVisibleTo("LyraEuropa.Diagnostics.Tests")]
