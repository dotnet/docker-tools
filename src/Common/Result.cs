// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.DockerTools.Common;

public readonly record struct Unit
{
    public static Unit Value => default;
}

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

    public Task<Result<TNext, TError>> BindAsync<TNext>(Func<TValue, Task<Result<TNext, TError>>> next)
        where TNext : notnull =>
        this switch
        {
            TValue value => next(value),
            TError error => Task.FromResult<Result<TNext, TError>>(error),
        };

    public Result<TValue, TError> BindIf(bool condition, Func<TValue, Result<TValue, TError>> next) =>
        condition ? Bind(next) : this;

    public Task<Result<TValue, TError>> BindAsyncIf(bool condition, Func<TValue, Task<Result<TValue, TError>>> next) =>
        condition ? BindAsync(next) : Task.FromResult(this);

    public Result<TNext, TError> Map<TNext>(Func<TValue, TNext> map)
        where TNext : notnull =>
        this switch
        {
            TValue value => map(value),
            TError error => error,
        };

    public async Task<Result<TNext, TError>> MapAsync<TNext>(Func<TValue, Task<TNext>> map)
        where TNext : notnull =>
        this switch
        {
            TValue value => await map(value),
            TError error => error,
        };

    public Result<TValue, TNextError> MapError<TNextError>(Func<TError, TNextError> map)
        where TNextError : notnull =>
        this switch
        {
            TValue value => value,
            TError error => map(error),
        };
}

public static class ResultExtensions
{
    extension<TValue, TError>(Task<Result<TValue, TError>> resultTask)
        where TValue : notnull
        where TError : notnull
    {
        public async Task<Result<TNext, TError>> Bind<TNext>(Func<TValue, Result<TNext, TError>> next)
            where TNext : notnull =>
            (await resultTask).Bind(next);

        public async Task<Result<TNext, TError>> BindAsync<TNext>(Func<TValue, Task<Result<TNext, TError>>> next)
            where TNext : notnull =>
            await (await resultTask).BindAsync(next);

        public async Task<Result<TValue, TError>> BindIf(bool condition, Func<TValue, Result<TValue, TError>> next) =>
            (await resultTask).BindIf(condition, next);

        public async Task<Result<TValue, TError>> BindAsyncIf(
            bool condition,
            Func<TValue, Task<Result<TValue, TError>>> next) =>
            await (await resultTask).BindAsyncIf(condition, next);

        public async Task<Result<TNext, TError>> Map<TNext>(Func<TValue, TNext> map)
            where TNext : notnull =>
            (await resultTask).Map(map);

        public async Task<Result<TNext, TError>> MapAsync<TNext>(Func<TValue, Task<TNext>> map)
            where TNext : notnull =>
            await (await resultTask).MapAsync(map);

        public async Task<Result<TValue, TNextError>> MapError<TNextError>(Func<TError, TNextError> map)
            where TNextError : notnull =>
            (await resultTask).MapError(map);
    }

    extension<TResource, TError>(Result<TResource, TError> result)
        where TResource : notnull, IAsyncDisposable
        where TError : notnull
    {
        public Task<Result<TNext, TError>> UsingAsync<TNext>(Func<TResource, Task<Result<TNext, TError>>> use)
            where TNext : notnull =>
            result.BindAsync(async resource =>
            {
                await using (resource)
                {
                    return await use(resource);
                }
            });
    }

    extension<TResource, TError>(Task<Result<TResource, TError>> resultTask)
        where TResource : notnull, IAsyncDisposable
        where TError : notnull
    {
        public async Task<Result<TNext, TError>> UsingAsync<TNext>(Func<TResource, Task<Result<TNext, TError>>> use)
            where TNext : notnull =>
            await (await resultTask).UsingAsync(use);
    }

    extension<TInput>(IEnumerable<TInput> items)
    {
        /// <summary>
        /// Apply the function to each item in the collection and collect the results.
        /// If any item results in an error, stop traversal and returns that error.
        /// </summary>
        /// <typeparam name="TOutput">The type of the successful result for each item.</typeparam>
        /// <typeparam name="TError">The type of the error.</typeparam>
        /// <param name="selector">The function to apply to each item.</param>
        /// <returns>A Result containing a list of successful results or the first encountered error.</returns>
        public async Task<Result<IReadOnlyList<TOutput>, TError>> TraverseAsync<TOutput, TError>(
            Func<TInput, Task<Result<TOutput, TError>>> selector)
                where TOutput : notnull
                where TError : notnull
        {
            List<TOutput> results = [];

            foreach (TInput item in items)
            {
                Result<TOutput, TError> itemResult = await selector(item);

                switch (itemResult)
                {
                    case TOutput value:
                        results.Add(value);
                        break;

                    case TError error:
                        return error;
                }
            }

            return results;
        }
    }
}
