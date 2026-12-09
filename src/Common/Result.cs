// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.DockerTools.Common;

public sealed record Errors<TError>(IReadOnlyList<TError> Items)
    where TError : notnull;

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

    extension<TOutput, TError>(IEnumerable<Result<TOutput, TError>> results)
        where TOutput : notnull
        where TError : notnull
    {
        public Result<IReadOnlyList<TOutput>, Errors<TError>> SequenceAll()
        {
            List<TOutput> values = [];
            List<TError> errors = [];

            foreach (Result<TOutput, TError> itemResult in results)
            {
                switch (itemResult)
                {
                    case TOutput value:
                        values.Add(value);
                        break;

                    case TError error:
                        errors.Add(error);
                        break;
                }
            }

            return errors.Count > 0 ? new Errors<TError>(errors) : values;
        }
    }

    extension<TInput>(IEnumerable<TInput> items)
    {
        /// <summary>
        /// Apply the function to every item in the collection, collecting all values or all errors.
        /// </summary>
        public Result<IReadOnlyList<TOutput>, Errors<TError>> TraverseAll<TOutput, TError>(
            Func<TInput, Result<TOutput, TError>> selector)
            where TOutput : notnull
            where TError : notnull =>
            items.Select(selector).SequenceAll();
    }
}
