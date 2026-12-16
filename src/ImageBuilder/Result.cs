// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Microsoft.DotNet.ImageBuilder;

// Holds either a value or an error. The held object's type tells which, so T and TError must be unrelated types.
internal readonly union Result<T, TError>(T, TError)
    where T : notnull
    where TError : notnull;

internal static class ResultExtensions
{
    extension<T, TError>(Result<T, TError> result)
        where T : notnull
        where TError : notnull
    {
        public Task<Result<TNext, TError>> BindAsync<TNext>(Func<T, Task<Result<TNext, TError>>> next)
            where TNext : notnull => result switch
            {
                T value => next(value),
                TError error => Task.FromResult<Result<TNext, TError>>(error),
            };

        public Task<Result<TNext, TError>> BindAsync<TNext>(
            Func<T, CancellationToken, Task<Result<TNext, TError>>> next,
            CancellationToken cancellationToken)
            where TNext : notnull =>
            result.BindAsync(value => next(value, cancellationToken));

        public Result<TNext, TError> Map<TNext>(Func<T, TNext> map)
            where TNext : notnull => result switch
            {
                T value => map(value),
                TError error => error,
            };

        public Result<T, TNextError> MapError<TNextError>(Func<TError, TNextError> map)
            where TNextError : notnull => result switch
            {
                T value => value,
                TError error => map(error),
            };
    }

    extension<T1, TError>(Result<T1, TError[]> first)
        where T1 : notnull
        where TError : notnull
    {
        // Combines two independent Results, accumulating errors from both when either fails.
        public Result<TResult, TError[]> Combine<T2, TResult>(
            Result<T2, TError[]> second,
            Func<T1, T2, TResult> combine)
            where T2 : notnull
            where TResult : notnull => (first, second) switch
            {
                (T1 value1, T2 value2) => combine(value1, value2),
                (TError[] errors1, TError[] errors2) => errors1.Concat(errors2).ToArray(),
                (TError[] errors1, _) => errors1,
                (_, TError[] errors2) => errors2,
            };
    }

    extension<T>(IEnumerable<T> items)
    {
        // Maps every item to a Result in parallel and combines them.
        // Every item runs even when others fail, so an error result holds every item's error.
        public async Task<Result<TNext[], TError[]>> TraverseInParallelAsync<TNext, TError>(
            Func<T, CancellationToken, Task<Result<TNext, TError>>> map,
            int maxDegreeOfParallelism,
            CancellationToken cancellationToken)
            where TNext : notnull
            where TError : notnull
        {
            T[] itemArray = items.ToArray();
            Result<TNext, TError>[] results = new Result<TNext, TError>[itemArray.Length];

            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = maxDegreeOfParallelism,
                CancellationToken = cancellationToken,
            };

            await Parallel.ForEachAsync(
                itemArray.Index(),
                parallelOptions,
                async (entry, ct) => results[entry.Index] = await map(entry.Item, ct));

            List<TNext> values = [];
            List<TError> errors = [];
            foreach (Result<TNext, TError> result in results)
            {
                switch (result)
                {
                    case TNext value:
                        values.Add(value);
                        break;
                    case TError error:
                        errors.Add(error);
                        break;
                }
            }

            if (errors.Count > 0)
            {
                return errors.ToArray();
            }

            return values.ToArray();
        }
    }

    extension<T, TError>(Task<Result<T, TError>> resultTask)
        where T : notnull
        where TError : notnull
    {
        public async Task<Result<TNext, TError>> BindAsync<TNext>(Func<T, Task<Result<TNext, TError>>> next)
            where TNext : notnull
        {
            Result<T, TError> result = await resultTask;
            return await result.BindAsync(next);
        }

        public async Task<Result<TNext, TError>> MapAsync<TNext>(Func<T, TNext> map)
            where TNext : notnull
        {
            Result<T, TError> result = await resultTask;
            return result.Map(map);
        }

        public async Task<Result<T, TNextError>> MapErrorAsync<TNextError>(Func<TError, TNextError> map)
            where TNextError : notnull
        {
            Result<T, TError> result = await resultTask;
            return result.MapError(map);
        }
    }
}
