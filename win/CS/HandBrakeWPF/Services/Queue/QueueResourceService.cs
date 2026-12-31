// --------------------------------------------------------------------------------------------------------------------
// <copyright file="QueueResourceService.cs" company="HandBrake Project (http://handbrake.fr)">
//   This file is part of the HandBrake source code - It may be used under the terms of the GNU General Public License.
// </copyright>
// <summary>
//   Defines the QueueResourceService type.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace HandBrakeWPF.Services.Queue
{
    using System;
    using System.Collections.Generic;

    using HandBrake.Interop.Interop;
    using HandBrake.Interop.Interop.Interfaces.Model.Encoders;

    using HandBrakeWPF.Services.Encode.Model;
    using HandBrakeWPF.Services.Interfaces;

    public class QueueResourceService
    {
        private readonly IUserSettingService userSettingService;

        public class ResourceUsage
        {
            public int CpuInstances { get; set; }

            public int QuickSyncInstances { get; set; }

            public int QuickSyncLimit { get; set; }

            public int NvencInstances { get; set; }

            public int NvencLimit { get; set; }

            public int VcnInstances { get; set; }

            public int VcnLimit { get; set; }

            public int MediaFoundationInstances { get; set; }

            public int MediaFoundationLimit { get; set; }

            public int MaxInstances { get; set; }
        }

        private readonly object lockObj = new object();

        private readonly HashSet<Guid> qsvInstances = new HashSet<Guid>();
        private readonly HashSet<Guid> nvencInstances = new HashSet<Guid>();
        private readonly HashSet<Guid> vceInstances = new HashSet<Guid>();
        private readonly HashSet<Guid> mfInstances = new HashSet<Guid>();
        private readonly HashSet<Guid> totalInstances = new HashSet<Guid>();

        private List<int> qsvGpus = new List<int>();
        private int intelGpuCounter = -1; // Always default to the first card when allocating. 

        private int maxAllowedInstances;
        private int cpuSlotsLimit;
        private bool intelligentSchedulingEnabled;
        private int totalQsvInstances;
        private int totalVceInstances;
        private int totalNvidiaInstances;
        private int totalMfInstances; 

        // Number of concurrently running software (CPU) encoder jobs. Used to cap
        // each job's encoder threads so parallel jobs share the CPU instead of
        // oversubscribing it.
        private int softwareEncoderCount;

        public QueueResourceService(IUserSettingService userSettingService)
        {
            this.userSettingService = userSettingService;
            this.userSettingService.SettingChanged += this.UserSettingService_SettingChanged;
        }

        private void UserSettingService_SettingChanged(object sender, HandBrakeWPF.EventArgs.SettingChangedEventArgs e)
        {
            this.Init();
        }

        public int TotalActiveInstances
        {
            get
            {
                lock (this.lockObj)
                {
                    return this.totalInstances.Count;
                }
            }
        }

        /// <summary>
        /// Snapshot of current hardware encoder usage, for the live queue resource display.
        /// </summary>
        public ResourceUsage SnapshotUsage()
        {
            lock (this.lockObj)
            {
                return new ResourceUsage
                {
                    CpuInstances = this.totalInstances.Count - this.qsvInstances.Count - this.nvencInstances.Count - this.vceInstances.Count - this.mfInstances.Count,
                    QuickSyncInstances = this.qsvInstances.Count,
                    QuickSyncLimit = this.totalQsvInstances,
                    NvencInstances = this.nvencInstances.Count,
                    NvencLimit = this.totalNvidiaInstances,
                    VcnInstances = this.vceInstances.Count,
                    VcnLimit = this.totalVceInstances,
                    MediaFoundationInstances = this.mfInstances.Count,
                    MediaFoundationLimit = this.totalMfInstances,
                    MaxInstances = this.maxAllowedInstances,
                };
            }
        }

        public void Init()
        {
            this.intelligentSchedulingEnabled = this.userSettingService.GetUserSetting<bool>(UserSettingConstants.IntelligentParallelEncode);
            this.cpuSlotsLimit = this.userSettingService.GetUserSetting<int>(UserSettingConstants.SimultaneousEncodes);

            // Whether using hardware or not, some CPU is needed so don't allow more jobs than CPU.
            if (this.cpuSlotsLimit > Utilities.SystemInfo.MaximumSimultaneousInstancesSupported)
            {
                this.cpuSlotsLimit = Utilities.SystemInfo.MaximumSimultaneousInstancesSupported;
            }

            // Legacy global limit. Only used when intelligent scheduling is off; when it is on
            // the setting is reinterpreted as the maximum number of CPU (software) encodes and
            // hardware pools are capped by their real limits instead.
            this.maxAllowedInstances = this.cpuSlotsLimit;

            // Allow QSV adapter scaling. 
            this.qsvGpus = HandBrakeEncoderHelpers.GetQsvAdaptorList();
            this.totalQsvInstances = this.qsvGpus.Count * 2; // Allow two instances per GPU

            if (!this.intelligentSchedulingEnabled && this.cpuSlotsLimit == 1)
            {
                this.totalQsvInstances = 1;
                this.totalNvidiaInstances = 1;
                this.totalVceInstances = 1;
                this.totalMfInstances = 1;
                return;
            } 

            // NVEnc Support - (Most cards now support 5 with up-to-date drivers)
            this.totalNvidiaInstances = 5;

            // VCN Support
            this.totalVceInstances = 3;

            // ARM64 Support
            this.totalMfInstances = 1;
        }

        /// <summary>
        /// Non-blocking check used by the intelligent scheduler: whether the resource pool for
        /// this job currently has a free slot. Mirrors the pool limits in <see cref="GetToken"/>
        /// without allocating a token.
        /// </summary>
        public bool HasResourceCapacity(EncodeTask task)
        {
            lock (this.lockObj)
            {
                if (task.VideoEncoder.IsQuickSync)
                {
                    return this.PoolHasCapacity(task);
                }

                if (task.VideoEncoder.IsNVEnc)
                {
                    return this.PoolHasCapacity(task);
                }

                if (task.VideoEncoder.IsVCN)
                {
                    return this.PoolHasCapacity(task);
                }

                if (task.VideoEncoder.IsMediaFoundation)
                {
                    return this.PoolHasCapacity(task);
                }

                // Software (CPU) encode. When intelligent scheduling is on the SimultaneousEncodes
                // setting caps the number of CPU jobs; hardware jobs are not counted against it.
                return this.intelligentSchedulingEnabled
                    ? this.softwareEncoderCount < this.cpuSlotsLimit
                    : this.TotalActiveInstances <= this.maxAllowedInstances;
            }
        }

        /// <summary>
        /// Whether the hardware pool for the given task has a free slot. Mirrors the pool
        /// checks in <see cref="GetToken"/> without allocating a token. When intelligent
        /// scheduling is on, hardware pools are capped by their real limits only.
        /// </summary>
        private bool PoolHasCapacity(EncodeTask task)
        {
            int poolCount;
            int poolLimit;
            if (task.VideoEncoder.IsQuickSync)
            {
                poolCount = this.qsvInstances.Count;
                poolLimit = this.totalQsvInstances;
            }
            else if (task.VideoEncoder.IsNVEnc)
            {
                poolCount = this.nvencInstances.Count;
                poolLimit = this.totalNvidiaInstances;
            }
            else if (task.VideoEncoder.IsVCN)
            {
                poolCount = this.vceInstances.Count;
                poolLimit = this.totalVceInstances;
            }
            else
            {
                poolCount = this.mfInstances.Count;
                poolLimit = this.totalMfInstances;
            }

            if (poolCount >= poolLimit)
            {
                return false;
            }

            return this.intelligentSchedulingEnabled || this.TotalActiveInstances <= this.maxAllowedInstances;
        }

        public Guid? GetToken(EncodeTask task)
        {
            lock (this.lockObj)
            {
                if (task.VideoEncoder.IsQuickSync)
                {
                    if (this.PoolHasCapacity(task))
                    {
                        this.AllocateIntelGPU(task);

                        Guid guid = Guid.NewGuid();
                        this.qsvInstances.Add(guid);
                        this.totalInstances.Add(guid);
                        return guid;
                    }

                    return Guid.Empty; // Busy
                }
                else if (task.VideoEncoder.IsNVEnc)
                {
                    if (this.PoolHasCapacity(task))
                    {
                        Guid guid = Guid.NewGuid();
                        this.nvencInstances.Add(guid);
                        this.totalInstances.Add(guid);
                        return guid;
                    }

                    return Guid.Empty; // Busy
                }
                else if (task.VideoEncoder.IsVCN)
                {
                    if (this.PoolHasCapacity(task))
                    {
                        Guid guid = Guid.NewGuid();
                        this.vceInstances.Add(guid);
                        this.totalInstances.Add(guid);
                        return guid;
                    }

                    return Guid.Empty; // Busy
                }
                else if (task.VideoEncoder.IsMediaFoundation)
                {
                    if (this.PoolHasCapacity(task))
                    {
                        Guid guid = Guid.NewGuid();
                        this.mfInstances.Add(guid);
                        this.totalInstances.Add(guid);
                        return guid;
                    }

                    return Guid.Empty; // Busy
                }
                else
                {
                    bool hasCapacity = this.intelligentSchedulingEnabled
                        ? this.softwareEncoderCount < this.cpuSlotsLimit
                        : this.TotalActiveInstances <= this.maxAllowedInstances;

                    if (hasCapacity)
                    {
                        Guid guid = Guid.NewGuid();
                        this.totalInstances.Add(guid);
                        this.softwareEncoderCount++;
                        return guid;
                    }
                    else
                    {
                        return Guid.Empty; // Busy
                    }
                }
            }
        }

        public void ClearTokens()
        {
            lock (this.lockObj)
            {
                qsvInstances.Clear();
                nvencInstances.Clear();
                vceInstances.Clear();
                mfInstances.Clear();
                this.totalInstances.Clear();
                this.softwareEncoderCount = 0;
            }
        }

        /// <summary>
        /// Number of currently running software (CPU) encoder jobs, or 1 when
        /// the intelligent thread cap should be ignored.
        /// </summary>
        public int SoftwareEncoderCount
        {
            get
            {
                lock (this.lockObj)
                {
                    return this.softwareEncoderCount;
                }
            }
        }

        public void ReleaseToken(HBVideoEncoder encoder, Guid? unlockKey)
        {
            if (unlockKey == null)
            {
                return;
            }

            lock (this.lockObj)
            {
                if (this.totalInstances.Contains(unlockKey.Value))
                {
                    this.totalInstances.Remove(unlockKey.Value);
                }

                if (encoder.IsQuickSync)
                {
                    if (this.qsvInstances.Contains(unlockKey.Value))
                    {
                        this.qsvInstances.Remove(unlockKey.Value);
                    }
                }
                else if (encoder.IsNVEnc)
                {
                    if (this.nvencInstances.Contains(unlockKey.Value))
                    {
                        this.nvencInstances.Remove(unlockKey.Value);
                    }
                }
                else if (encoder.IsVCN)
                {
                    if (this.vceInstances.Contains(unlockKey.Value))
                    {
                        this.vceInstances.Remove(unlockKey.Value);
                    }
                }
                else if (encoder.IsMediaFoundation)
                {
                    if (this.mfInstances.Contains(unlockKey.Value))
                    {
                        this.mfInstances.Remove(unlockKey.Value);
                    }
                }
                else if (!encoder.IsHardwareEncoder)
                {
                    if (this.softwareEncoderCount > 0)
                    {
                        this.softwareEncoderCount--;
                    }
                }
            }
        }

        private void AllocateIntelGPU(EncodeTask task)
        {
            if (this.qsvGpus.Count <= 1)
            {
                return; // Not a multi-Intel-GPU system.
            }

            if (task.ExtraAdvancedArguments.Contains("gpu"))
            {
                return; // Users choice
            }

            if (!this.userSettingService.GetUserSetting<bool>(UserSettingConstants.ProcessIsolationEnabled))
            {
                return; // Multi-Process encoding is disabled.
            }

            if (this.userSettingService.GetUserSetting<int>(UserSettingConstants.SimultaneousEncodes) <= 1)
            {
                return; // Multi-Process encoding is disabled.
            }

            if (this.qsvInstances.Count == 0)
            {
                // Reset to -1 if we have no encoders currently in use.
                this.intelGpuCounter = -1; 
            }
            
            this.intelGpuCounter = this.intelGpuCounter + 1;
            int modulus = this.intelGpuCounter % 2;

            // For now, it's not expected we'll see users with more than 2 Intel GPUs. Typically 1 CPU, 1 Discrete will likely be the norm.
            // Use the modulus of the above counter to flip between the 2 Intel encoders. 
            // We set GPU for the jobs  1, 3, 5, 7, 9 to index 0
            // We set the GPU for jobs 2, 4, 5, 8, 10  to index 1 
            if (modulus == 1)
            {
                // GPU List 1
                task.ExtraAdvancedArguments = string.IsNullOrEmpty(task.ExtraAdvancedArguments)
                                                  ? string.Format("gpu={0}", this.qsvGpus[1])
                                                  : string.Format("gpu={1}:{0}", task.ExtraAdvancedArguments, this.qsvGpus[1]);
            }
            else
            {
                // GPU List 0
                task.ExtraAdvancedArguments = string.IsNullOrEmpty(task.ExtraAdvancedArguments)
                    ? string.Format("gpu={0}", this.qsvGpus[0])
                    : string.Format("gpu={1}:{0}", task.ExtraAdvancedArguments, this.qsvGpus[0]);
            }
        }
    }
}
