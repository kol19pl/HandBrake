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
        /// Picks the next job that can start. Priority:
        /// 1. Earliest hardware job whose resource pool has a free slot, so hardware
        ///    (NVENC / VCN / QSV / MF) encodes run in parallel with CPU jobs even when a
        ///    long run of CPU jobs sits ahead of them in the queue.
        /// 2. Earliest job (CPU or hardware) whose resource pool has a free slot.
        /// 3. Nothing: returns null so the caller waits and retries instead of starting a
        ///    job whose resource pool is full.
        /// </summary>
        /// <param name="waiting">Waiting encode jobs, in user-defined queue order.</param>
        /// <param name="isResourceFree">Returns true when the job's resource pool has a free slot.</param>
        /// <param name="isHardware">Returns true when the job uses a hardware encoder.</param>
        /// <returns>The job to start, or null when every waiting job's pool is full.</returns>
        public QueueTask SelectNextJob(IList<QueueTask> waiting, System.Func<QueueTask, bool> isResourceFree, System.Func<QueueTask, bool> isHardware)
        {
            if (waiting == null || isResourceFree == null || isHardware == null)
            {
                return null;
            }

            // First pass: start the earliest hardware job with a free slot. This lets a
            // hardware job at the back of the queue run in parallel with CPU jobs instead
            // of waiting behind every earlier CPU job.
            foreach (QueueTask task in waiting)
            {
                if (task == null || task.TaskType != QueueTaskType.EncodeTask)
                {
                    continue;
                }

                if (isHardware(task) && isResourceFree(task))
                {
                    return task;
                }
            }

            // Second pass: start the earliest job (CPU or hardware) with a free slot.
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

            // Every waiting job's resource pool is full. Return null so the caller waits and
            // retries on the next poll instead of starting a job that cannot run yet.
            return null;
        }
    }
}