// --------------------------------------------------------------------------------------------------------------------
// <copyright file="QueueScheduler.cs" company="HandBrake Project (http://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Selects the next queue job to run so that jobs using different hardware or
//   CPU resources can encode in parallel, instead of the strict first-in-first-out
//   order used by the base queue.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Queue
{
    using System.Collections.Generic;

    using HandBrakeWPF.Services.Queue.Model;

    public class QueueScheduler
    {
        /// <summary>
        /// Picks the next job that can start without blocking on a busy resource pool.
        /// </summary>
        /// <param name="waiting">Waiting encode jobs, in user-defined queue order.</param>
        /// <param name="isResourceFree">Returns true when the job's resource pool has a free slot.</param>
        /// <returns>The job to start, or null when every waiting job is blocked on a busy pool.</returns>
        public QueueTask SelectNextJob(IList<QueueTask> waiting, System.Func<QueueTask, bool> isResourceFree)
        {
            if (waiting == null || isResourceFree == null)
            {
                return null;
            }

            // First pass: start the earliest job whose resource pool is free. This keeps the
            // user's ordering within a pool while letting a later job on a different pool
            // (e.g. AV1 on CPU) run in parallel with earlier jobs on a busy pool.
            foreach (QueueTask task in waiting)
            {
                if (task == null || task.TaskType != QueueTaskType.EncodeTask)
                {
                    continue;
                }

                if (isResourceFree(task))
                {
                    return task;
                }
            }

            // Second pass: nothing is free right now. Fall back to the earliest waiting job so
            // the caller can decide how to handle the busy state (the queue normally waits and
            // retries, matching the previous behaviour).
            foreach (QueueTask task in waiting)
            {
                if (task != null && task.TaskType == QueueTaskType.EncodeTask)
                {
                    return task;
                }
            }

            return null;
        }
    }
}