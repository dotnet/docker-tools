// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Microsoft.DotNet.ImageBuilder;

public static class TaskHelper
{
    /// <summary>
    /// Acts as an overload of <see cref="Task.WhenAll(IEnumerable{Task})"/> that adds timeout logic.
    /// </summary>
    public static async Task WhenAll(IEnumerable<Task> tasks, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task allTasks = Task.WhenAll(tasks);
        Task delay = Task.Delay(timeout, cancellationToken);
        Task completedTask = await Task.WhenAny(allTasks, delay);
        if (completedTask == delay)
        {
            await delay;
            throw new TimeoutException($"Timed out after waiting '{timeout}'.");
        }

        await allTasks;
    }

    /// <summary>
    /// Acts as an overload of <see cref="Task.WhenAll{TResult}(IEnumerable{Task{TResult}})"/> that adds timeout logic.
    /// </summary>
    public static async Task<TResult[]> WhenAll<TResult>(IEnumerable<Task<TResult>> tasks, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task<TResult[]> allTasks = Task.WhenAll(tasks);
        Task delay = Task.Delay(timeout, cancellationToken);
        Task completedTask = await Task.WhenAny(allTasks, delay);
        if (completedTask == delay)
        {
            await delay;
            throw new TimeoutException($"Timed out after waiting '{timeout}'.");
        }

        return await allTasks;
    }

    public static async Task<(List<TResult> Succeeded, List<(TItem Item, Exception Exception)> Failures)>
        RunConcurrentlyAsync<TItem, TResult>(
            IEnumerable<TItem> items,
            int maxConcurrency,
            Func<TItem, CancellationToken, Task<TResult>> action,
            CancellationToken cancellationToken)
    {
        TItem[] itemArray = items.ToArray();
        TResult[] results = new TResult[itemArray.Length];
        Exception?[] exceptions = new Exception?[itemArray.Length];

        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = maxConcurrency,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, itemArray.Length),
            parallelOptions,
            async (index, ct) =>
            {
                try
                {
                    results[index] = await action(itemArray[index], ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    exceptions[index] = ex;
                }
            });

        List<TResult> succeeded = [];
        List<(TItem Item, Exception Exception)> failures = [];

        for (int index = 0; index < itemArray.Length; index++)
        {
            if (exceptions[index] is { } exception)
            {
                failures.Add((itemArray[index], exception));
            }
            else
            {
                succeeded.Add(results[index]);
            }
        }

        return (succeeded, failures);
    }

    public static async Task<List<(TItem Item, Exception Exception)>> RunConcurrentlyAsync<TItem>(
        IEnumerable<TItem> items,
        int maxConcurrency,
        Func<TItem, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        (_, List<(TItem Item, Exception Exception)> failures) = await RunConcurrentlyAsync(
            items,
            maxConcurrency,
            async (item, ct) =>
            {
                await action(item, ct);
                return true;
            },
            cancellationToken);

        return failures;
    }
}
