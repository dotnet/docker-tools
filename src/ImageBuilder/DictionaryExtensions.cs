// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

namespace Microsoft.DotNet.ImageBuilder;

public static class DictionaryExtensions
{
    extension<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> source)
        where TKey : notnull
    {
        public Dictionary<TKey, TValue> WithOverrides(IReadOnlyDictionary<TKey, TValue> overrides)
        {
            Dictionary<TKey, TValue> result = [];

            foreach ((TKey key, TValue value) in source)
            {
                result[key] = value;
            }

            foreach ((TKey key, TValue value) in overrides)
            {
                result[key] = value;
            }

            return result;
        }
    }
}
