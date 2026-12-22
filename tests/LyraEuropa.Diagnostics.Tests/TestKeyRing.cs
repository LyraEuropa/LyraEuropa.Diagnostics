// SPDX-License-Identifier: EUPL-1.2
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The data protection keys of a test host, in its own memory. By default every host shares the key ring of the user's
/// profile, and the first one to write a key there (on Linux, where nothing encrypts it at rest) logs a warning: a test
/// that asserts a request logs none then passed or failed with the order of the tests. Nothing is filtered out of the
/// captured log: the key simply never reaches a disk.
/// </summary>
internal static class TestKeyRing
{
    public static IServiceCollection AddTestKeyRing(this IServiceCollection services) =>
        services.Configure<KeyManagementOptions>(options =>
        {
            options.XmlRepository = new MemoryRepository();
            options.XmlEncryptor = new NullXmlEncryptor();
        });

    private sealed class MemoryRepository : IXmlRepository
    {
        private readonly Lock _gate = new();
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_gate)
                return _elements.Select(element => new XElement(element)).ToList();
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_gate)
                _elements.Add(new XElement(element));
        }
    }
}
