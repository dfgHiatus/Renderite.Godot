using System.Collections.Generic;
using System.Text;
using Godot;
using Renderite.Godot.Source.Desktop;
using Renderite.Godot.Source.Helpers;
using Renderite.Shared;

namespace Renderite.Godot.Source;

public partial class InputManager : Node
{
    public static InputManager Instance;

    private readonly StringBuilder _typeDelta = new();

    private List<string> _droppedFiles = [];

    private Vector2 _mouseDelta = Vector2.Zero;
    private float _scrollDelta = 0.0f;

    private readonly HashSet<MouseButton> _heldButtons = [];

    private bool _lastMouseLocked;
    private Vector2I? _lastLockPosition;

    private readonly InputState _inputState = new InputState
    {
        keyboard = new KeyboardState
        {
            heldKeys = [],
        },
        window = new WindowState(),
        mouse = new MouseState
        {
            isActive = true,
        },
    };

    public override void _Ready()
    {
        base._Ready();
        Instance = this;
        GetWindow().FilesDropped += (files => { _droppedFiles.AddRange(files); });
        //the other window gets the releases then. godot forgets its pressed keys without an event, and keeps the mouse buttons
        GetWindow().FocusExited += () =>
        {
            if (QaMode.Enabled) return;
            _inputState.keyboard.heldKeys.Clear();
            _heldButtons.Clear();
        };
    }

    public override void _Input(InputEvent @event)
    {
        if (QaMode.Enabled && @event.Device != QaMode.Device) return;
        switch (@event)
        {
            case InputEventKey { Pressed: true } keyDown:
                _inputState.keyboard.heldKeys.Add(keyDown.Keycode.ToRenderite(keyDown.Location));
                if (keyDown.Unicode > 0)
                    _typeDelta.Append((char)keyDown.Unicode);
                else
                {
                    switch (keyDown.Keycode)
                    {
                        case global::Godot.Key.Backspace:
                            _typeDelta.Append('\b');
                            break;
                        case global::Godot.Key.Enter:
                            _typeDelta.Append('\n');
                            break;
                    }
                }

                break;

            case InputEventKey keyUp:
                _inputState.keyboard.heldKeys.Remove(keyUp.Keycode.ToRenderite(keyUp.Location));
                break;

            case InputEventMouseMotion motion:
                var delta = motion.Relative;
                delta.Y = -delta.Y; // Unity has this flipped it seems
                _mouseDelta += delta;
                break;

            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp } wheelUp:
                _scrollDelta += wheelUp.Factor;
                break;

            case InputEventMouseButton { ButtonIndex: MouseButton.WheelDown } wheelDown:
                _scrollDelta -= wheelDown.Factor;
                break;

            case InputEventMouseButton { Pressed: true } buttonDown:
                _heldButtons.Add(buttonDown.ButtonIndex);
                break;

            case InputEventMouseButton buttonUp:
                _heldButtons.Remove(buttonUp.ButtonIndex);
                break;
        }
    }

    private bool IsPressed(MouseButton button) => QaMode.Enabled ? QaMode.HeldButton == button : _heldButtons.Contains(button);

    public InputState GetInputState()
    {
        var mouseScreenPosition = QaMode.Enabled ? QaMode.MousePosition : GetViewport().GetMousePosition() * GetViewport().GetScreenTransform();

        _inputState.keyboard.typeDelta = _typeDelta.ToString();

        _inputState.window.isWindowFocused = QaMode.Enabled || GetWindow().HasFocus();
        _inputState.window.windowResolution = GetWindow().Size.ToRenderite();
        _inputState.window.dragAndDropEvent = _droppedFiles.Count != 0
            ? new DragAndDropEvent
            {
                paths = _droppedFiles,
                dropPoint = new RenderVector2i() // NOTE: don't bother with this, it isn't actually used for anything 
            }
            : null;

        _inputState.mouse.directDelta = _mouseDelta.ToRenderite();
        _inputState.mouse.desktopPosition = (QaMode.Enabled ? Vector2.Zero : DisplayList.GetCursorPosition()).ToRenderite();
        _inputState.mouse.windowPosition = mouseScreenPosition.ToRenderite();
        _inputState.mouse.scrollWheelDelta =
            new RenderVector2(0.0f, _scrollDelta * 15.0f); // arbitrary factor, it just felt WAY too slow
        _inputState.mouse.leftButtonState = IsPressed(MouseButton.Left);
        _inputState.mouse.rightButtonState = IsPressed(MouseButton.Right);
        _inputState.mouse.middleButtonState = IsPressed(MouseButton.Middle);
        _inputState.mouse.button4State = IsPressed(MouseButton.Xbutton1);
        _inputState.mouse.button5State = IsPressed(MouseButton.Xbutton2);
        _inputState.vr = HeadOutputManager.Instance.GetVRInputState();

        _typeDelta.Clear();
        _mouseDelta = Vector2.Zero;
        _scrollDelta = 0.0f;
        _droppedFiles = [];
        return _inputState;
    }

    public void Handle(OutputState state)
    {
        if (QaMode.Enabled) return; //don't take the cursor away from whoever is using the PC
        var newLockPos = state.lockCursorPosition?.ToGodot();

        if (newLockPos.HasValue)
        {
            var currentPos = GetViewport().GetMousePosition() * GetViewport().GetScreenTransform();
            _mouseDelta -= currentPos - (Vector2)newLockPos;
            Input.WarpMouse(newLockPos.Value);
        }

        if (state.lockCursor == _lastMouseLocked && newLockPos == _lastLockPosition)
            return;

        var previousLockPos = _lastLockPosition;
        _lastMouseLocked = state.lockCursor;
        _lastLockPosition = newLockPos;

        if (state.lockCursor)
        {
            Input.MouseMode = newLockPos.HasValue
                ? Input.MouseModeEnum.ConfinedHidden
                : Input.MouseModeEnum.Captured;
        }
        else
        {
            Input.MouseMode = Input.MouseModeEnum.Visible;
            if (previousLockPos.HasValue)
            {
                var currentPos = GetViewport().GetMousePosition() * GetViewport().GetScreenTransform();
                _mouseDelta -= currentPos - (Vector2)previousLockPos.Value;
                Input.WarpMouse(previousLockPos.Value);
            }
        }
    }
}