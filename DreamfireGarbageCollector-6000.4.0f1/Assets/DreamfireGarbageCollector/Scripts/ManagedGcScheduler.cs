using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace DreamfireGarbageCollector.Scripts
{
    [DefaultExecutionOrder(-10000)]
    public sealed class ManagedGcScheduler : MonoBehaviour
    {
        public static ManagedGcScheduler Instance { get; private set; }

        [Header("Tune per target platform")]
        [Tooltip("0 uses Silksong's system RAM based threshold (384-1024 MB).")]
        [SerializeField, Min(0)] int managedBudgetMb = 0;
        [SerializeField, Min(0.1f)] float sampleIntervalSeconds = 1f;
        [SerializeField, Range(0.5f, 1f)] float rearmAtBudgetFraction = 1f;
        [SerializeField, Min(1f)] float minCollectionSpacingSeconds = 1f;
        [SerializeField, Min(1)] int maxManagedBudgetMb = 1024;
        [SerializeField, Min(1f)] float idleSeconds = 300f;
        [SerializeField, Min(1f)] float idleCollectionIntervalSeconds = 120f;

        public long LastBeforeBytes { get; private set; }
        public long LastAfterBytes { get; private set; }
        public double LastDurationMs { get; private set; }
        public int CollectionCount { get; private set; }
        public int AutomaticCollectionCount { get; private set; }
        public int IdleCollectionCount { get; private set; }
        public double EffectiveBudgetMb { get; private set; }
        public bool DisabledManualCollect { get; set; }

        private bool _ownsGcMode = false;
        private bool _budgetCollectionArmed = true;
        private bool _cleanupInProgress;
        private double _nextSampleTime = 0.0f;
        private double _lastCollectionTime = double.NegativeInfinity;
        private double _lastInputTime;
        private double _lastIdleCollectionTime;
        private readonly Queue<double> _automaticCollectionTimes = new Queue<double>(5);

        private void Awake()
        {
            if(Instance != null && Instance != this)
            {
                Debug.LogError("Only one ManagedGcScheduler may be active.", this);
                enabled = false;
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void OnEnable()
        {
            if (Instance != this || Application.isEditor || GarbageCollector.isIncremental) return;

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled)
            {
                Debug.LogError("GC mode is already controlled by another system.", this);
                enabled = false;
                return;
            }

            GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
            _ownsGcMode = true;
            EffectiveBudgetMb = managedBudgetMb > 0
                ? managedBudgetMb
                : Math.Max(384.0, Math.Min(maxManagedBudgetMb, SystemInfo.systemMemorySize * 0.12102111566341002));
            _budgetCollectionArmed = true;
            _nextSampleTime = 0;
            _automaticCollectionTimes.Clear();
            _lastInputTime = Time.realtimeSinceStartupAsDouble;
            _lastIdleCollectionTime = _lastInputTime;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        private void OnDisable()
        {
            if (!_ownsGcMode) return;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            if (GarbageCollector.GCMode == GarbageCollector.Mode.Disabled) GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
            _cleanupInProgress = false;
            _ownsGcMode = false;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (!_ownsGcMode) return;

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled)
            {
                Debug.LogError("GC mode changed externally; scheduler is stopping.", this);
                enabled = false;
                return;
            }

            double now = Time.realtimeSinceStartupAsDouble;
            if (HadMeaningfulInput()) NotifyActivity();
            if (now < _nextSampleTime) return;
            _nextSampleTime = now + sampleIntervalSeconds;

            long usedBytes = Profiler.GetMonoUsedSizeLong();
            long rearmBytes = (long)(BudgetBytes() * rearmAtBudgetFraction);

            if (usedBytes <= rearmBytes)
            {
                _budgetCollectionArmed = true;
            }

            if (now - _lastInputTime >= idleSeconds && now - _lastIdleCollectionTime >= idleCollectionIntervalSeconds && usedBytes >= BudgetBytes() / 2)
            {
                CollectNow(compacting: true);
                IdleCollectionCount++;
                _lastIdleCollectionTime = now;
                return;
            }

            if (usedBytes > BudgetBytes() && _budgetCollectionArmed && now - _lastCollectionTime >= minCollectionSpacingSeconds)
            {
                _budgetCollectionArmed = false;
                CollectNow();
                AutomaticCollectionCount++;
                _automaticCollectionTimes.Enqueue(now);
                while (_automaticCollectionTimes.Count > 5) _automaticCollectionTimes.Dequeue();
                if (_automaticCollectionTimes.Count == 5 && now - _automaticCollectionTimes.Peek() < 4 * 120.0)
                {
                    EffectiveBudgetMb *= 1.1;
                    _automaticCollectionTimes.Clear();
                }

                _budgetCollectionArmed = LastAfterBytes < BudgetBytes() * rearmAtBudgetFraction;
                if (!_budgetCollectionArmed)
                {
                    Debug.LogWarning($"Managed memory remains above the GC threshold: " + $"{LastAfterBytes / (1024 * 1024)} MB / {EffectiveBudgetMb:F0} MB.", this);
                }
            }
        }

        public void Collect()
        {
            if (!DisabledManualCollect) CollectNow();
        }

        public void CollectNow()
        {
            CollectNow(compacting: false);
        }

        private void CollectNow(bool compacting)
        {
            if (!_ownsGcMode) return;
            LastBeforeBytes = Profiler.GetMonoUsedSizeLong();
            double start = Time.realtimeSinceStartupAsDouble;
            GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: compacting);
            }
            finally
            {
                GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
            }
            double end = Time.realtimeSinceStartupAsDouble;
            LastAfterBytes = Profiler.GetMonoUsedSizeLong();
            LastDurationMs = (end - start) * 1000.0;
            _lastCollectionTime = end;
            CollectionCount++;
        }

        public IEnumerator CleanupAfterSceneUnload()
        {
            if (_cleanupInProgress || !_ownsGcMode) yield break;
            _cleanupInProgress = true;
            try
            {
                yield return Resources.UnloadUnusedAssets();
                CollectNow();
            }
            finally
            {
                _cleanupInProgress = false;
            }
        }

        private void OnSceneUnloaded(Scene scene)
        {
            if (!_cleanupInProgress) StartCoroutine(CleanupAfterSceneUnload());
        }

        private bool HadMeaningfulInput()
        {
            Keyboard keyboard = Keyboard.current;
            if (keyboard != null && keyboard.anyKey.wasPressedThisFrame) return true;

            Mouse mouse = Mouse.current;
            if (mouse != null && (mouse.leftButton.wasPressedThisFrame || mouse.rightButton.wasPressedThisFrame || mouse.middleButton.wasPressedThisFrame)) return true;

            foreach (Gamepad gamepad in Gamepad.all)
            {
                if (gamepad.leftStick.ReadValue().sqrMagnitude > 0.09f || gamepad.rightStick.ReadValue().sqrMagnitude > 0.09f || gamepad.dpad.ReadValue().sqrMagnitude > 0.09f || gamepad.leftTrigger.ReadValue() > 0.3f || gamepad.rightTrigger.ReadValue() > 0.3f) return true;
                if (gamepad.buttonSouth.wasPressedThisFrame || gamepad.buttonNorth.wasPressedThisFrame || gamepad.buttonEast.wasPressedThisFrame || gamepad.buttonWest.wasPressedThisFrame || gamepad.startButton.wasPressedThisFrame || gamepad.selectButton.wasPressedThisFrame || gamepad.leftShoulder.wasPressedThisFrame || gamepad.rightShoulder.wasPressedThisFrame || gamepad.leftStickButton.wasPressedThisFrame || gamepad.rightStickButton.wasPressedThisFrame) return true;
            }
            return false;
        }

        public void NotifyActivity()
        {
            _lastInputTime = Time.realtimeSinceStartupAsDouble;
        }

        private long BudgetBytes() => (long)(EffectiveBudgetMb * 1024 * 1024);
    }
}
