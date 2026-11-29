using System.Diagnostics;
using CoreAnimation;
using CoreGraphics;
using Foundation;
using Microsoft.Maui.Controls;
using UIKit;

namespace AppoMobi.Gestures
{
#if MACCATALYST
    /// <summary>
    /// macOS sends a scroll event in phase MayBegin (or Began) when fingers land on the trackpad, also to end a coasting
    /// scroll, and then often keeps that touch to itself: UIKit passes neither on. An app-wide AppKit event monitor sees
    /// it, so a soft tap stops the library's coasting scroll as it stops a native one.
    /// </summary>
    static class MacTrackpadTouch
    {
        const ulong ScrollWheelMask = 1UL << 22; // NSEventMaskScrollWheel
        const nuint PhaseBegan = 0x1, PhaseMayBegin = 0x20;
        static IntPtr _monitor;

        /// <summary>Fingers landed on the trackpad. Main thread.</summary>
        public static event Action FingersLanded;

        /// <summary>macOS's own momentum after a trackpad swipe moved, in points (dx, dy, same sign as a UIKit pan's
        /// translation). Main thread.</summary>
        public static event Action<double, double> MomentumScrolled;

        /// <summary>macOS ended its momentum: it ran out, or fingers touched the trackpad to stop it. Main thread.</summary>
        public static event Action MomentumEnded;

        /// <summary>The monitor runs: the system momentum is available.</summary>
        public static bool Active => _monitor != IntPtr.Zero;

        const nuint MomentumBegan = 0x1, MomentumChanged = 0x4, MomentumEndedPhase = 0x8, MomentumCancelled = 0x10;

        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern double SendDouble(IntPtr receiver, IntPtr selector);

        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern unsafe IntPtr SendAddMonitor(IntPtr receiver, IntPtr selector, ulong mask, ObjCRuntime.BlockLiteral* handler);

        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern nuint SendUInt(IntPtr receiver, IntPtr selector);

        public static unsafe void Ensure()
        {
            if (_monitor != IntPtr.Zero)
                return;
            try
            {
                var nsEvent = ObjCRuntime.Class.GetHandle("NSEvent");
                if (nsEvent == IntPtr.Zero)
                    return;
                delegate* unmanaged<IntPtr, IntPtr, IntPtr> trampoline = &OnEvent;
                using var block = new ObjCRuntime.BlockLiteral(trampoline, null, typeof(MacTrackpadTouch), nameof(OnEvent));
                _monitor = SendAddMonitor(nsEvent, ObjCRuntime.Selector.GetHandle("addLocalMonitorForEventsMatchingMask:handler:"), ScrollWheelMask, &block);
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
            }
        }

        [System.Runtime.InteropServices.UnmanagedCallersOnly]
        static IntPtr OnEvent(IntPtr block, IntPtr nsEvent)
        {
            try
            {
                var phase = SendUInt(nsEvent, ObjCRuntime.Selector.GetHandle("phase"));
                var momentum = SendUInt(nsEvent, ObjCRuntime.Selector.GetHandle("momentumPhase"));
                var dx = SendDouble(nsEvent, ObjCRuntime.Selector.GetHandle("scrollingDeltaX"));
                var dy = SendDouble(nsEvent, ObjCRuntime.Selector.GetHandle("scrollingDeltaY"));
                Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} NSEvent scroll phase={phase} momentumPhase={momentum} dy={dy:0.0}"); // TEMP-LOG
                if ((phase & (PhaseMayBegin | PhaseBegan)) != 0)
                    FingersLanded?.Invoke();
                if ((momentum & (MomentumBegan | MomentumChanged)) != 0 && (dx != 0 || dy != 0))
                    MomentumScrolled?.Invoke(dx, dy);
                else if ((momentum & (MomentumEndedPhase | MomentumCancelled)) != 0)
                    MomentumEnded?.Invoke();
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
            }
            return nsEvent; // the event goes on as usual
        }
    }
#endif

#if MACCATALYST
    class TouchRecognizer : UIGestureRecognizer, IUIGestureRecognizerDelegate, IUIContextMenuInteractionDelegate
#else
    class TouchRecognizer : UIGestureRecognizer, IUIGestureRecognizerDelegate
#endif
    {
        volatile PlatformTouchEffect _parent;
        UIView _view;

        private bool _disposed;

        // Store button info per touch ID (iOS 13.4+)
        private Dictionary<long, (MouseButton button, int buttonNumber)> _touchButtonMap =
            new Dictionary<long, (MouseButton, int)>();

        public TouchRecognizer(UIView view, PlatformTouchEffect parent)
        {
            _view = view;
            _parent = parent;
            // UIKit holds touchesEnded of the views below until a recognizer ends or fails; this one stays Possible,
            // so native views hosted inside the canvas would never see their touch end
            DelaysTouchesEnded = false;
        }

        #region Lock Pan

        void CheckLockPan()
        {
            if (_disposed || _parent == null || _parent.FormsEffect == null)
                return;

            this.CancelsTouchesInView = false;

            // the pan recognizer takes no touches (ShouldReceiveTouch), only trackpad and mouse-wheel scrolls: a Mac (Mac
            // Catalyst) gets them in every mode; iPhone and iPad keep their touch behavior
            var panning = _parent.FormsEffect.TouchMode is TouchHandlingStyle.Lock or TouchHandlingStyle.Manual;
#if MACCATALYST
            panning = true;
#endif
            if (panning)
            {
                AttachPanning();
            }
            else if (_childPanGestureRecognizer != null)
            {
                DetachPanning();
            }

            if (_parent.FormsEffect.TouchMode == TouchHandlingStyle.Lock)
            {
                LockTouch();
            }
            else if (_parent.FormsEffect.TouchMode == TouchHandlingStyle.Manual)
            {
                SoftLockTouch();
            }
            else
            {
                UnlockTouch();
            }
        }

        private UIPanGestureRecognizer _childPanGestureRecognizer; // Reference to child UIPanGestureRecognizer
        private UIGestureRecognizer _parentScrollViewRecognizer; // Reference to parent ScrollView's recognizer

        void AttachPanning()
        {
            if (_childPanGestureRecognizer != null)
                return;
#if MACCATALYST
            MacTrackpadTouch.Ensure();
#endif

            // trackpad (continuous: coasts on after the fingers lift) and mouse wheel (discrete notches) apart
            _childPanGestureRecognizer = new UIPanGestureRecognizer(HandlePan)
            {
                CancelsTouchesInView = false, DelaysTouchesEnded = false, Delegate = this, AllowedScrollTypesMask = UIScrollTypeMask.Continuous
            };
            _view.AddGestureRecognizer(_childPanGestureRecognizer);

            _wheelPanGestureRecognizer = new UIPanGestureRecognizer(HandlePan)
            {
                CancelsTouchesInView = false, DelaysTouchesEnded = false, Delegate = this, AllowedScrollTypesMask = UIScrollTypeMask.Discrete
            };
            _view.AddGestureRecognizer(_wheelPanGestureRecognizer);
        }


        void DetachPanning()
        {
            StopMomentum();

            if (_childPanGestureRecognizer != null)
            {
                _view?.RemoveGestureRecognizer(_childPanGestureRecognizer);
                _childPanGestureRecognizer.Delegate = null;
                _childPanGestureRecognizer = null;
            }

            if (_wheelPanGestureRecognizer != null)
            {
                _view?.RemoveGestureRecognizer(_wheelPanGestureRecognizer);
                _wheelPanGestureRecognizer.Delegate = null;
                _wheelPanGestureRecognizer = null;
            }
        }

        private UIPanGestureRecognizer _wheelPanGestureRecognizer; // mouse wheel notches, no momentum

        // Momentum of a trackpad scroll: UIKit ends the pan when the fingers lift and sends nothing after, where macOS
        // and Windows keep scrolling until the speed fades. The scroll goes on here with the release velocity, slowing
        // down as UIScrollView does (DecelerationRateNormal, 0.998 per ms), until a new touch or scroll begins.
        private CADisplayLink _momentumLink;
        private PointF _momentumVelocity; // pixels per second
        private PointF _momentumPoint;
        private bool _systemMomentum; // Mac: waiting for or following macOS's own momentum (MacTrackpadTouch)
        private bool _systemMomentumMoving; // Mac: macOS's momentum moved the list since the fingers lifted
        private int _systemMomentumWait; // Mac: which lift the momentum wait belongs to

        /// <summary>A trackpad scroll is coasting after the fingers lifted (on the Mac: macOS's momentum moves it).</summary>
        bool Coasting => _momentumLink != null || _systemMomentum && _systemMomentumMoving;
        private double _momentumLast;

        // a touch or a click ended the trackpad scroll: what that scroll still sends (its end, macOS momentum) moves
        // nothing until a new scroll begins, as in native Mac apps
        private bool _scrollEndedByTouch;

        private bool _scrollMoved; // the trackpad scroll moved since it began
        private bool _scrollCaughtGlide; // the trackpad scroll began on a coasting one: fingers landed to stop it
        private double _scrollTravel; // points the trackpad scroll moved since it began
        private PointF _scrollHeld; // pixels held back while fingers that caught a coasting list have not scrolled yet

        void StartMomentum(PointF point, PointF velocity)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} StartMomentum vy={velocity.Y:0}"); // TEMP-LOG
            StopMomentum();
            var minimum = 50 * TouchEffect.Density;
            if (Math.Abs(velocity.X) < minimum && Math.Abs(velocity.Y) < minimum)
                return;

            _momentumPoint = point;
            _momentumVelocity = velocity;
            _momentumLast = 0;
#if MACCATALYST
            MacTrackpadTouch.FingersLanded += OnFingersLanded;
            if (MacTrackpadTouch.Active)
            {
                // the coasting is macOS's own: the curve every Mac app follows, and it ends when the fingers touch the
                // trackpad, also for a soft tap macOS keeps to itself
                _systemMomentum = true;
                MacTrackpadTouch.MomentumScrolled += OnSystemMomentum;
                MacTrackpadTouch.MomentumEnded += OnSystemMomentumEnded;
                // a slow lift gets no momentum from macOS: stop waiting for it, or the next click would count as one
                // that stops a coasting list
                var wait = ++_systemMomentumWait;
                NSTimer.CreateScheduledTimer(0.15, false, _ =>
                {
                    if (wait == _systemMomentumWait && _systemMomentum && !_systemMomentumMoving)
                        StopMomentum();
                });
                return;
            }
#endif
            _momentumLink = CADisplayLink.Create(OnMomentumFrame);
            _momentumLink.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);
        }

        /// <summary>A touch stops the coasting scroll; the press that comes with it then taps nothing.</summary>
        void StopMomentumByTouch()
        {
            if (Coasting && _parent != null)
                _parent.ScrollStoppedAt = NSProcessInfo.ProcessInfo.SystemUptime;
            StopMomentum();
        }

#if MACCATALYST
        void OnFingersLanded() => StopMomentumByTouch();

        void OnSystemMomentum(double dx, double dy)
        {
            if (_parent == null || _disposed)
            {
                StopMomentum();
                return;
            }
            _systemMomentumMoving = true;
            _parent.FireEventScroll(0, _momentumPoint,
                new PointF((float)(dx * TouchEffect.Density), (float)(dy * TouchEffect.Density)));
        }

        void OnSystemMomentumEnded() => StopMomentum();
#endif

        void StopMomentum()
        {
            if (Coasting) Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} StopMomentum (running) system={_systemMomentum} v={_momentumVelocity.Y:0}"); // TEMP-LOG
#if MACCATALYST
            MacTrackpadTouch.FingersLanded -= OnFingersLanded;
            MacTrackpadTouch.MomentumScrolled -= OnSystemMomentum;
            MacTrackpadTouch.MomentumEnded -= OnSystemMomentumEnded;
#endif
            _systemMomentum = false;
            _systemMomentumMoving = false;
            _momentumLink?.Invalidate();
            _momentumLink = null;
        }

        void OnMomentumFrame()
        {
            var link = _momentumLink;
            if (link == null || _parent == null || _disposed)
            {
                StopMomentum();
                return;
            }

            var now = link.Timestamp;
            if (_momentumLast == 0)
            {
                _momentumLast = now;
                return;
            }

            var dt = now - _momentumLast;
            _momentumLast = now;

            var decay = (float)Math.Pow(0.998, dt * 1000);
            _momentumVelocity = new PointF(_momentumVelocity.X * decay, _momentumVelocity.Y * decay);
            var delta = new PointF((float)(_momentumVelocity.X * dt), (float)(_momentumVelocity.Y * dt));

            var stop = 20 * TouchEffect.Density;
            if (Math.Abs(_momentumVelocity.X) < stop && Math.Abs(_momentumVelocity.Y) < stop)
            {
                StopMomentum();
                return;
            }

            _parent.FireEventScroll(0, _momentumPoint, delta);
        }

        /// <summary>
        /// Handles the pan gesture action.
        /// For Lock mode: just blocks parent scrollviews by existing.
        /// For SoftLock mode: controlled dynamically via State in TouchesMoved.
        /// Also handles scroll events (two-finger scroll on trackpad).
        /// </summary>
        /// <param name="gesture">The UIPanGestureRecognizer triggering the action.</param>
        private void HandlePan(UIPanGestureRecognizer gesture)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} pan={(gesture == _childPanGestureRecognizer ? "trackpad" : "wheel")} state={gesture.State} moved={_scrollMoved} endedByTouch={_scrollEndedByTouch} momentum={_momentumLink != null} t={gesture.TranslationInView(_view).Y:0.0} v={gesture.VelocityInView(_view).Y:0}"); // TEMP-LOG
            if (gesture.State == UIGestureRecognizerState.Began)
            {
                // fingers landing on the trackpad (a new scroll, or the start of a tap-to-click) stop the coasting one
                _scrollCaughtGlide = Coasting;
                StopMomentumByTouch();
                _scrollEndedByTouch = false;
                _scrollMoved = false;
                _scrollTravel = 0;
                _scrollHeld = PointF.Empty;
            }

            if (_scrollEndedByTouch && gesture == _childPanGestureRecognizer)
            {
                gesture.SetTranslation(CGPoint.Empty, _view);
                return;
            }

            if (gesture.State == UIGestureRecognizerState.Ended && gesture == _childPanGestureRecognizer && _parent != null)
            {
                // fingers that landed and lifted without scrolling (a tap) start no coasting: UIKit still reports the
                // velocity of the scroll before
                // fingers landing on a coasting list to stop it (a soft tap) move it a few points too: that is no new
                // flick, the list stays stopped as in native Mac apps
                // ponytail: fixed 24 pt travel tells a tap from a re-flick; make it time-based if short re-flicks get eaten
                if (!_scrollMoved || _scrollCaughtGlide && _scrollTravel < 24)
                    return;
                var location = gesture.LocationInView(_view);
                var velocity = gesture.VelocityInView(_view);
                StartMomentum(
                    new PointF((float)(location.X * TouchEffect.Density), (float)(location.Y * TouchEffect.Density)),
                    new PointF((float)(velocity.X * TouchEffect.Density), (float)(velocity.Y * TouchEffect.Density)));
                return;
            }

            // Handle two-finger trackpad scroll  
            if (gesture.State == UIGestureRecognizerState.Changed && _parent != null)
            {
                // Get the translation - this is the scroll delta for two-finger scroll
                var translation = gesture.TranslationInView(_view);
                var location = gesture.LocationInView(_view);

                // Convert to pixel coordinates
                var point = new PointF(
                    (float)(location.X * TouchEffect.Density),
                    (float)(location.Y * TouchEffect.Density)
                );

                var delta = new PointF(
                    (float)(translation.X * TouchEffect.Density),
                    (float)(translation.Y * TouchEffect.Density)
                );

                // Only fire if there's actual movement
                if (delta.X != 0 || delta.Y != 0)
                {
                    _scrollMoved = true;
                    _scrollTravel += Math.Abs(translation.X) + Math.Abs(translation.Y);
                    Debug.WriteLine(
                        $"[Pan/Scroll] Delta: ({delta.X:F2}, {delta.Y:F2}) at ({point.X:F0}, {point.Y:F0})");

                    // fingers that landed on a coasting list hold their few points until they really scroll: a soft tap
                    // that stops the list does not nudge it
                    _scrollHeld = new PointF(_scrollHeld.X + delta.X, _scrollHeld.Y + delta.Y);
                    gesture.SetTranslation(CGPoint.Empty, _view);
                    if (_scrollCaughtGlide && _scrollTravel < 24)
                        return;
                    delta = _scrollHeld;
                    _scrollHeld = PointF.Empty;

                    // Fire wheel event for scroll
                    _parent.FireEventScroll(0, point, delta);

                    // Reset translation for next event
                    gesture.SetTranslation(CGPoint.Empty, _view);
                }
            }
        }

        #endregion

        public void Detach()
        {
            try
            {
#if MACCATALYST
                if (_contextMenuInteraction != null)
                {
                    _view?.RemoveInteraction(_contextMenuInteraction);
                    _contextMenuInteraction = null;
                }
#endif

                if (_twoFingerTapRecognizer != null)
                {
                    _view?.RemoveGestureRecognizer(_twoFingerTapRecognizer);
                }

                if (_hoverRecognizer != null)
                {
                    _view?.RemoveGestureRecognizer(_hoverRecognizer);
                    _hoverRecognizer = null;
                }

                _view?.RemoveGestureRecognizer(this);

                DetachPanning();
            }
            catch (Exception e)
            {
                //might still crash when detaching from a destroyed view
                Console.WriteLine(e);
            }
        }

        public void Attach()
        {
            _view?.AddGestureRecognizer(this);

            // Enable pointer events (iOS 13.4+)
            if (_view != null && UIDevice.CurrentDevice.CheckSystemVersion(13, 4))
            {
                _view.UserInteractionEnabled = true;
                _view.MultipleTouchEnabled = true;

                // Hover tracking: a mouse / trackpad pointer or a hovering Apple Pencil (iPad, Mac Catalyst). An iPhone has
                // neither, and there the recognizer reported a hover where a finger had just lifted.
                if (UIDevice.CurrentDevice.UserInterfaceIdiom != UIUserInterfaceIdiom.Phone)
                {
                    _hoverRecognizer = new UIHoverGestureRecognizer(HandleHover);
                    _view.AddGestureRecognizer(_hoverRecognizer);

                    // Secondary click (right button, two-finger trackpad click) of a mouse or trackpad. Not on an
                    // iPhone, and it receives pointer touches only (ShouldReceiveTouch): on iOS 26 a plain finger tap
                    // satisfied ButtonMaskRequired and every tap also sent a mouse right click.
                    _twoFingerTapRecognizer = new UITapGestureRecognizer(HandleTwoFingerTap)
                    {
                        ButtonMaskRequired = UIEventButtonMask.Secondary, Delegate = this
                    };
                    _view.AddGestureRecognizer(_twoFingerTapRecognizer);

#if MACCATALYST
                    // Mac Catalyst does not give the secondary button to a tap recognizer or to the touch path: a
                    // right click, a two-finger click and a Control-click arrive only as a context menu request.
                    // The interaction reports it and shows no menu of its own, the app opens its own.
                    _contextMenuInteraction = new UIContextMenuInteraction(this);
                    _view.AddInteraction(_contextMenuInteraction);
#endif
                }
            }

            CheckLockPan();
        }

        PointF _lastPoint;
        private UITapGestureRecognizer _twoFingerTapRecognizer;
        private UIHoverGestureRecognizer _hoverRecognizer;

        public override bool ShouldRequireFailureOfGestureRecognizer(UIGestureRecognizer otherGestureRecognizer)
        {
            return false;
        }

        private bool ShouldRecLocked(UIGestureRecognizer gesturerecognizer, UIGestureRecognizer othergesturerecognizer)
        {
            if (othergesturerecognizer == _childPanGestureRecognizer
                || othergesturerecognizer == _wheelPanGestureRecognizer
                || othergesturerecognizer == _twoFingerTapRecognizer ||
                othergesturerecognizer == this)
            {
                return true; // Allow simultaneous recognition with child UIPanGestureRecognizer
            }

            // Capture reference to parent ScrollView's pan recognizer for SoftLock mode
            if (_parent.FormsEffect.TouchMode == TouchHandlingStyle.Manual)
            {
                if (othergesturerecognizer is UIPanGestureRecognizer &&
                    othergesturerecognizer != _childPanGestureRecognizer &&
                    _parentScrollViewRecognizer == null)
                {
                    _parentScrollViewRecognizer = othergesturerecognizer;
                    Debug.WriteLine($"Captured parent recognizer: {othergesturerecognizer.GetType().Name}");
                }
            }

            return false;
        }

        private bool SetTrueCapture(UIGestureRecognizer gesturerecognizer, UIGestureRecognizer othergesturerecognizer)
        {
            // Capture reference to parent ScrollView's pan recognizer for SoftLock mode
            if (_parent.FormsEffect.TouchMode == TouchHandlingStyle.Manual)
            {
                if (othergesturerecognizer is UIPanGestureRecognizer &&
                    othergesturerecognizer != _childPanGestureRecognizer &&
                    _parentScrollViewRecognizer == null)
                {
                    _parentScrollViewRecognizer = othergesturerecognizer;
                    Debug.WriteLine($"Captured parent recognizer: {othergesturerecognizer.GetType().Name}");
                }
            }

            return true;
        }

        private bool SetTrue(UIGestureRecognizer gesturerecognizer, UIGestureRecognizer othergesturerecognizer)
        {
            return true;
        }

        private bool SetFalse(UIGestureRecognizer gesturerecognizer, UIGestureRecognizer othergesturerecognizer)
        {
            return false;
        }

        void SoftLockTouch()
        {
            // For SoftLock: recognize simultaneously and require us to fail to pass gesture to parent
            ShouldBeRequiredToFailBy = SetFalse;
            ShouldRecognizeSimultaneously = SetTrueCapture;
        }

        void LockTouch()
        {
            ShouldBeRequiredToFailBy = SetFalse;
            ShouldRecognizeSimultaneously = ShouldRecLocked;
        }

        private bool ShouldEvent(UIGestureRecognizer gesturerecognizer, UIEvent @event)
        {
            return true;
        }

        // Implement ShouldReceiveTouch from IUIGestureRecognizerDelegate
        [Export("gestureRecognizer:shouldReceiveTouch:")]
        public bool ShouldReceiveTouch(UIGestureRecognizer recognizer, UITouch touch)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} ShouldReceiveTouch rec={(recognizer == _childPanGestureRecognizer ? "trackpad" : recognizer == _wheelPanGestureRecognizer ? "wheel" : recognizer == _twoFingerTapRecognizer ? "twoFingerTap" : recognizer.GetType().Name)} touch={touch.Type} phase={touch.Phase} momentum={_momentumLink != null}"); // TEMP-LOG
            // For the child pan recognizer (scroll handler), reject direct touches
            // Only accept trackpad/mouse scroll events (which don't come through as touches)
            if (recognizer == _childPanGestureRecognizer || recognizer == _wheelPanGestureRecognizer)
            {
                Debug.WriteLine($"[ShouldReceiveTouch] Pan recognizer rejecting touch type: {touch.Type}");
                return false; // Disallow touches, only allow trackpad/mouse scroll
            }

            // the secondary click recognizer: a mouse or trackpad click only, never a finger
            if (recognizer == _twoFingerTapRecognizer)
            {
                return touch.Type == UITouchType.IndirectPointer;
            }

            return true; // Allow touches for other recognizers
        }

        void UnlockTouch()
        {
            if (UIDevice.CurrentDevice.CheckSystemVersion(13, 4))
            {
                ShouldReceiveEvent = ShouldEvent;
            }

            ShouldBeRequiredToFailBy = null;
            ShouldRecognizeSimultaneously = null;
        }

        private bool IsViewOrAncestorHidden(UIView view)
        {
            if (view == null)
            {
                return false;
            }

            return view.Hidden || view.Alpha == 0 || IsViewOrAncestorHidden(view.Superview);
        }

        #region Pointer Event Handling (iOS 13.4+)

        private (MouseButton button, int buttonNumber)? GetButtonFromEvent(UIEvent evt)
        {
            // Use UIEvent.ButtonMask (iOS 13.4+) for reliable button detection
            // Reference: https://developer.apple.com/videos/play/wwdc2020/10094/
            // IMPORTANT: ButtonMask shows CURRENTLY pressed buttons, so check this during TouchesBegan
            // and store the result per touch ID for use in TouchesEnded

            if (evt == null)
                return null;

            // Check ButtonMask property - requires iOS 13.4+
            var buttonMask = evt.ButtonMask;

            // Primary button (left click)
            if ((buttonMask & UIEventButtonMask.Primary) != 0)
                return (MouseButton.Left, 1);

            // Secondary button (right click)
            if ((buttonMask & UIEventButtonMask.Secondary) != 0)
                return (MouseButton.Right, 2);

            // No buttons pressed (happens during release or hover)
            return null;
        }

        private PointerDeviceType GetPointerDeviceType(UITouch touch)
        {
            // Check for Apple Pencil (stylus)
            if (touch.Type == UITouchType.Stylus)
                return PointerDeviceType.Pen;

            // Mouse or trackpad click (iOS 13.4+). Indirect is the Apple TV remote, not a pointer. UIKit marks pointer
            // clicks only when the app declares UIApplicationSupportsIndirectInputEvents = true in Info.plist; without
            // it they arrive as plain finger touches.
            if (touch.Type == UITouchType.IndirectPointer)
                return PointerDeviceType.Mouse;

            // Direct touch
            return PointerDeviceType.Touch;
        }

        private PointF GetPointFromTouch(UITouch touch)
        {
            var locationInView = touch.LocationInView(_view);
            return new PointF((float)(locationInView.X * TouchEffect.Density),
                (float)(locationInView.Y * TouchEffect.Density));
        }

        private bool IsPointerEvent(UITouch touch)
        {
            // iOS 13.4+ provides TouchType.IndirectPointer for mouse/trackpad input (see GetPointerDeviceType)
            return touch.Type == UITouchType.IndirectPointer || touch.Type == UITouchType.Stylus;
        }

        private MouseButtons GetCurrentPressedButtons(UIEvent evt)
        {
            var buttonMask = evt.ButtonMask;
            MouseButtons result = MouseButtons.None;

            if ((buttonMask & UIEventButtonMask.Primary) != 0)
                result |= MouseButtons.Left;
            if ((buttonMask & UIEventButtonMask.Secondary) != 0)
                result |= MouseButtons.Right;

            return result;
        }

        private void HandleHover(UIHoverGestureRecognizer recognizer)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} hover state={recognizer.State} momentum={_momentumLink != null}"); // TEMP-LOG
            if (_parent == null || IsViewOrAncestorHidden(this.View))
                return;

            // Began / Changed are hover moves; Ended / Cancelled mean the pointer is gone, not that it moved there
            if (recognizer.State != UIGestureRecognizerState.Began && recognizer.State != UIGestureRecognizerState.Changed)
                return;

            var location = recognizer.LocationInView(_view);
            var point = new PointF((float)(location.X * TouchEffect.Density),
                (float)(location.Y * TouchEffect.Density));

            // Fire hover event (no button pressed during hover)
            _parent.FireEventPointerWithMouse(0, point, GetHoverDeviceType(recognizer), 1.0f);
        }

        /// <summary>
        /// A hovering Apple Pencil reports its height above the screen (zOffset, iOS / Mac Catalyst 16.1+); a mouse or
        /// trackpad pointer always reports 0.
        /// </summary>
        private static PointerDeviceType GetHoverDeviceType(UIHoverGestureRecognizer recognizer)
        {
            if ((OperatingSystem.IsIOSVersionAtLeast(16, 1) || OperatingSystem.IsMacCatalystVersionAtLeast(16, 1))
                && recognizer.ZOffset > 0)
                return PointerDeviceType.Pen;

            return PointerDeviceType.Mouse;
        }

        private void HandleTwoFingerTap(UITapGestureRecognizer recognizer)
        {
            if (_parent == null || IsViewOrAncestorHidden(this.View))
                return;

            if (recognizer.State == UIGestureRecognizerState.Ended)
            {
                var location = recognizer.LocationInView(_view);
                var point = new PointF((float)(location.X * TouchEffect.Density),
                    (float)(location.Y * TouchEffect.Density));

                Debug.WriteLine($"[TwoFingerTap] Detected at ({point.X:F0}, {point.Y:F0})");

                // Fire right-click event (two-finger tap = secondary button according to WWDC 2020)
                // Fire both pressed and released for a complete click
                _parent.FireEventWithMouse(0, TouchActionType.Pointer, point,
                    MouseButton.Right, 2, MouseButtonState.Pressed, MouseButtons.Right,
                    PointerDeviceType.Mouse, 1.0f);

                _parent.FireEventWithMouse(0, TouchActionType.Pointer, point,
                    MouseButton.Right, 2, MouseButtonState.Released, MouseButtons.None,
                    PointerDeviceType.Mouse, 1.0f);
            }
        }

#if MACCATALYST
        private UIContextMenuInteraction _contextMenuInteraction;

        /// <summary>
        /// Mac Catalyst asks for a context menu: a right click, a two-finger click or a Control-click. It is reported
        /// as the secondary button's press and release, as <see cref="HandleTwoFingerTap"/> does, and no menu is
        /// returned so that none of UIKit's own shows: the app opens whatever it wants where the click was.
        /// </summary>
        [Export("contextMenuInteraction:configurationForMenuAtLocation:")]
        public UIContextMenuConfiguration GetConfigurationForMenu(UIContextMenuInteraction interaction, CGPoint location)
        {
            if (_parent == null || IsViewOrAncestorHidden(this.View))
                return null;

            var point = new PointF((float)(location.X * TouchEffect.Density), (float)(location.Y * TouchEffect.Density));

            _parent.FireEventWithMouse(0, TouchActionType.Pointer, point,
                MouseButton.Right, 2, MouseButtonState.Pressed, MouseButtons.Right,
                PointerDeviceType.Mouse, 1.0f);

            _parent.FireEventWithMouse(0, TouchActionType.Pointer, point,
                MouseButton.Right, 2, MouseButtonState.Released, MouseButtons.None,
                PointerDeviceType.Mouse, 1.0f);

            return null;
        }
#endif

        #endregion

        // touches = touches of interest; evt = all touches of type UITouch
        public override void TouchesBegan(NSSet touches, UIEvent evt)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} TouchesBegan state={State} buttons={evt?.ButtonMask} momentum={_momentumLink != null}"); // TEMP-LOG
            // a touch or a click stops a coasting trackpad scroll; that press only stops it, it taps nothing (as a press
            // that stops a fling), the next press taps
            StopMomentumByTouch();
            _scrollEndedByTouch = true;

            base.TouchesBegan(touches, evt);

            if (IsViewOrAncestorHidden(this.View))
            {
                this.State = UIGestureRecognizerState.Failed;
                return;
            }

            _parent.CountFingers = (int)NumberOfTouches;

            // Debug logging to see what events we're receiving
            Debug.WriteLine(
                $"[TouchesBegan] Type:{evt.Type} Touches:{touches.Count} NumberOfTouches:{NumberOfTouches} ButtonMask:{evt.ButtonMask}");

            foreach (UITouch touch in touches.Cast<UITouch>())
            {
                long id = ((IntPtr)touch.Handle).ToInt64();

                // Check if this is a pointer event (mouse/pen) on iOS 13.4+
                if (IsPointerEvent(touch))
                {
                    var deviceType = GetPointerDeviceType(touch);
                    var point = GetPointFromTouch(touch);
                    var buttonInfo = GetButtonFromEvent(evt);
                    var pressedButtons = GetCurrentPressedButtons(evt);

                    if (buttonInfo.HasValue)
                    {
                        // Store button info for this touch ID to use later in TouchesEnded
                        _touchButtonMap[id] = buttonInfo.Value;

                        // Get pressure for Apple Pencil
                        var pressure = touch.Type == UITouchType.Stylus ? (float)touch.Force : 1.0f;

                        // Primary button (Left) uses Pressed event type for backward compatibility
                        // Secondary buttons use Pointer event type to avoid interfering with touch logic
                        var eventType = buttonInfo.Value.button == MouseButton.Left
                            ? TouchActionType.Pressed
                            : TouchActionType.Pointer;

                        var buttonState = MouseButtonState.Pressed;

                        _parent.FireEventWithMouse(id, eventType, point, buttonInfo.Value.button,
                            buttonInfo.Value.buttonNumber, buttonState, pressedButtons, deviceType, pressure);
                    }
                }
                else
                {
                    // Regular touch event
                    _parent.FireEvent(id, TouchActionType.Pressed, touch);
                }
            }

            _parent.isInsideView = true;

            CheckLockPan();
        }

        public override void TouchesMoved(NSSet touches, UIEvent evt)
        {
            base.TouchesMoved(touches, evt);

            _parent.CountFingers = (int)NumberOfTouches;

            foreach (UITouch touch in touches.Cast<UITouch>())
            {
                long id = ((IntPtr)touch.Handle).ToInt64();

                // Check if this is a pointer event (mouse/pen) on iOS 13.4+
                if (IsPointerEvent(touch))
                {
                    var deviceType = GetPointerDeviceType(touch);
                    var point = GetPointFromTouch(touch);
                    var pressedButtons = GetCurrentPressedButtons(evt);

                    // Get pressure for Apple Pencil
                    var pressure = touch.Type == UITouchType.Stylus ? (float)touch.Force : 1.0f;

                    // Fire move event with current button state
                    _parent.FireEventWithMouseMove(id, TouchActionType.Moved, point, pressedButtons, deviceType,
                        pressure);
                }
                else
                {
                    // Regular touch event
                    _parent.FireEvent(id, TouchActionType.Moved, touch);
                }
            }

            // For Manual mode: dynamically control gesture blocking based on WIllLock state
            if (_parent.FormsEffect.TouchMode == TouchHandlingStyle.Manual)
            {
                if (_parent.FormsEffect.WIllLock == ShareLockState.Unlocked)
                {
                    // Consumer didn't handle - fail child pan to release parent ScrollView
                    if (_childPanGestureRecognizer != null)
                    {
                        _childPanGestureRecognizer.State = UIGestureRecognizerState.Failed;
                        Debug.WriteLine("Child pan FAILED - releasing to parent");
                    }
                }
                else if (_parent.FormsEffect.WIllLock == ShareLockState.Locked)
                {
                    // Consumer wants control - fail parent ScrollView if it already started
                    if (_parentScrollViewRecognizer != null &&
                        _parentScrollViewRecognizer.State == UIGestureRecognizerState.Changed)
                    {
                        _parentScrollViewRecognizer.State = UIGestureRecognizerState.Cancelled;
                        Debug.WriteLine("Parent ScrollView CANCELLED - taking control");
                    }
                }
            }
        }

        public override void TouchesEnded(NSSet touches, UIEvent evt)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} TouchesEnded state={State} buttons={evt?.ButtonMask}"); // TEMP-LOG
            base.TouchesEnded(touches, evt);

            _parent.CountFingers = (int)NumberOfTouches;

            if (evt.ButtonMask == UIEventButtonMask.Secondary)
            {
                Debug.WriteLine("We GOT RIGHT CLICK !!!");
            }

            var uiTouches = touches.Cast<UITouch>();
            if (uiTouches.Count() > 0)
            {
                foreach (UITouch touch in uiTouches)
                {
                    CGPoint cgPoint = touch.LocationInView(this.View);
                    var xfPoint = new PointF((float)cgPoint.X, (float)cgPoint.Y);
                    bool isInside = CheckPointIsInsideRecognizer(xfPoint, this);
                    long id = ((IntPtr)touch.Handle).ToInt64();

                    // Check if this is a pointer event (mouse/pen) on iOS 13.4+
                    if (IsPointerEvent(touch))
                    {
                        var deviceType = GetPointerDeviceType(touch);
                        var point = GetPointFromTouch(touch);
                        var pressedButtons = GetCurrentPressedButtons(evt);

                        // Retrieve button info that was stored during TouchesBegan
                        // (ButtonMask is empty during release, so we need the stored value)
                        if (_touchButtonMap.TryGetValue(id, out var buttonInfo))
                        {
                            // Get pressure for Apple Pencil
                            var pressure = touch.Type == UITouchType.Stylus ? (float)touch.Force : 1.0f;

                            // Primary button (Left) uses Released event type for backward compatibility
                            // Secondary buttons use Pointer event type
                            var eventType = buttonInfo.button == MouseButton.Left
                                ? (isInside ? TouchActionType.Released : TouchActionType.Exited)
                                : TouchActionType.Pointer;

                            var buttonState = MouseButtonState.Released;

                            if (eventType != TouchActionType.Exited)
                            {
                                _parent.FireEventWithMouse(id, eventType, point, buttonInfo.button,
                                    buttonInfo.buttonNumber, buttonState, pressedButtons, deviceType, pressure);
                            }
                            else
                            {
                                _parent.FireEvent(id, TouchActionType.Exited, touch);
                            }

                            // Clean up stored button info for this touch
                            _touchButtonMap.Remove(id);
                        }
                    }
                    else
                    {
                        // Regular touch event
                        if (isInside)
                            _parent.FireEvent(id, TouchActionType.Released, touch);
                        else
                            _parent.FireEvent(id, TouchActionType.Exited, touch);
                    }
                }
            }
            else
            {
                _parent.FireEvent(0, TouchActionType.Released, PointF.Empty);
            }

            UnlockTouch();

            // Reset parent recognizer reference for next gesture
            _parentScrollViewRecognizer = null;
        }

        public override void TouchesCancelled(NSSet touches, UIEvent evt)
        {
            Console.WriteLine($"PANDBG {DateTime.Now:HH:mm:ss.fff} TouchesCancelled state={State}"); // TEMP-LOG
            base.TouchesCancelled(touches, evt);

            foreach (UITouch touch in touches.Cast<UITouch>())
            {
                long id = ((IntPtr)touch.Handle).ToInt64();
                _parent.FireEvent(id, TouchActionType.Cancelled, touch);

                // Clean up stored button info for this touch
                _touchButtonMap.Remove(id);
            }

            UnlockTouch();

            // Reset parent recognizer reference for next gesture
            _parentScrollViewRecognizer = null;
        }

        bool CheckPointIsInsideRecognizer(PointF xfPoint, TouchRecognizer recognizer)
        {
            if (xfPoint.Y < 0 || xfPoint.Y > recognizer.View.Bounds.Height)
            {
                return false;
            }

            if (xfPoint.X < 0 || xfPoint.X > recognizer.View.Bounds.Width)
            {
                return false;
            }

            return true;
        }


        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            _disposed = true;
        }
    }
}
