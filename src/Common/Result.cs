// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.DockerTools.Common;

public readonly union Result<TValue, TError>(TValue, TError)
    where TValue : notnull
    where TError : notnull
{
    public Result<TNext, TError> Bind<TNext>(Func<TValue, Result<TNext, TError>> next)
        where TNext : notnull =>
        this switch
        {
            TValue value => next(value),
            TError error => error,
        };

    public Result<TNext, TError> Map<TNext>(Func<TValue, TNext> map)
        where TNext : notnull =>
        this switch
        {
            TValue value => map(value),
            TError error => error,
        };
}

public static class ResultExtensions
{
    extension<TValue, TError>(Task<Result<TValue, TError>> resultTask)
        where TValue : notnull
        where TError : notnull
    {
        public async Task<Result<TNext, TError>> Map<TNext>(Func<TValue, TNext> map)
            where TNext : notnull =>
            (await resultTask).Map(map);
    }
}
