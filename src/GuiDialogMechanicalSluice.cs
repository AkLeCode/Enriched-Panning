using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	public class GuiDialogMechanicalSluice : GuiDialogBlockEntity
	{
		float waterLitres;
		float waterCapacityLitres = BlockEntityMechanicalSluice.ReservoirCapacityLitres;
		float trueSpeed;

		float chargeProgress;

		public GuiDialogMechanicalSluice(string dialogTitle, InventoryBase inventory, BlockPos blockEntityPosition, ICoreClientAPI capi)
			: base(dialogTitle, inventory, blockEntityPosition, capi)
		{
			if (!IsDuplicate) SetupDialog();
		}

		void SetupDialog()
		{
			ElementBounds liquidGaugeBounds = ElementBounds.Fixed(0, 1 + GuiStyle.TitleBarHeight, 40, 228);
			ElementBounds inputSlotBounds = ElementBounds.Fixed(50, 0 + GuiStyle.TitleBarHeight, 51, 51);
			ElementBounds progressBounds = ElementBounds.Fixed(52.5, 50 + GuiStyle.TitleBarHeight, 45, 85);
			ElementBounds outputGridBounds = ElementBounds.Fixed(50, 135 + GuiStyle.TitleBarHeight, 255, 102);
			ElementBounds infoTextBounds = ElementBounds.Fixed(110, 0 + GuiStyle.TitleBarHeight, 195, 136);

			ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
			bgBounds.BothSizing = ElementSizing.FitToChildren;

			ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

			ClearComposers();
			SingleComposer = capi.Gui.CreateCompo("mechanicalsluice-" + BlockEntityPosition, dialogBounds)
				.AddShadedDialogBG(bgBounds, true)
				.AddDialogTitleBar(DialogTitle, OnTitleBarClose)
				.BeginChildElements(bgBounds)
					.AddInset(liquidGaugeBounds.ForkBoundingParent(2, 2, 2, 2), 2)
					.AddDynamicCustomDraw(liquidGaugeBounds, WaterGaugeDraw, "waterGauge")
					.AddItemSlotGrid(Inventory, SendInvPacket, 1, new int[] { 1 }, inputSlotBounds, "inputSlot")
					.AddDynamicCustomDraw(progressBounds, ProgressBarDraw, "progressBar")
					.AddItemSlotGrid(Inventory, SendInvPacket, 5, new int[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }, outputGridBounds, "outputSlots")
					.AddRichtext(GetInfoText(), CairoFont.WhiteDetailText(), infoTextBounds, "informationText")
				.EndChildElements()
				.Compose();
		}

		// Vertical, texture-filled liquid gauge (rises from bottom) using the water item's in-container
		// texture, mirroring GuiDialogBarrel.fullnessMeterDraw.
		void WaterGaugeDraw(Context ctx, ImageSurface surface, ElementBounds bounds)
		{
			ItemSlot waterSlot = Inventory[0];
			if (waterSlot.Empty) return;

			float itemsPerLitre = 100f;
			WaterTightContainableProps props = BlockLiquidContainerBase.GetContainableProps(waterSlot.Itemstack);
			if (props != null) itemsPerLitre = props.ItemsPerLitre;

			float fraction = GameMath.Clamp(waterSlot.Itemstack.StackSize / itemsPerLitre / waterCapacityLitres, 0f, 1f);
			double offY = (1 - fraction) * bounds.InnerHeight;
			ctx.Rectangle(0, offY, bounds.InnerWidth, bounds.InnerHeight - offY);

			CompositeTexture tex = props?.Texture;
			if (tex == null)
			{
				JsonObject attributes = waterSlot.Itemstack.Collectible.Attributes;
				tex = attributes?["inContainerTexture"].AsObject<CompositeTexture>(null, waterSlot.Itemstack.Collectible.Code.Domain);
			}
			if (tex != null)
			{
				ctx.Save();
				Matrix matrix = ctx.Matrix;
				matrix.Scale(GuiElement.scaled(3.0), GuiElement.scaled(3.0));
				ctx.Matrix = matrix;
				AssetLocation texLoc = tex.Base.Clone().WithPathAppendixOnce(".png");
				GuiElement.fillWithPattern(capi, ctx, texLoc, true, false, tex.Alpha, 1f);
				ctx.Restore();
			}
		}

		// Sideways progress arrow (rotated 90 degrees), filling left-to-right with progress.
		void ProgressBarDraw(Context ctx, ImageSurface surface, ElementBounds bounds)
		{
			double fraction = chargeProgress;
			ctx.Save();
			// Pivot is InnerWidth/2,InnerHeight/2, but the pre-rotation translate needs W/H swapped since
			// the icon math below runs in rotated space. W/2,H/2 for both only works when width==height,
			// else it rotates around the wrong point and pushes the icon past the edge.
			Matrix rotated = ctx.Matrix;
			rotated.Translate(bounds.InnerWidth / 2, bounds.InnerHeight / 2);
			rotated.Rotate(Math.PI / 2);
			rotated.Translate(-(bounds.InnerHeight / 2), -(bounds.InnerWidth / 2));
			ctx.Matrix = rotated;
			Matrix m = ctx.Matrix;
			// InnerWidth is already GUIScale-scaled; convert back to raw units before combining with
			// the icon's raw-unit geometry (125) below, or it scales twice.
			double rawInnerWidth = bounds.InnerHeight / RuntimeEnv.GUIScale;
			m.Translate(GuiElement.scaled(Math.Max(0, (rawInnerWidth - 125) / 2)), GuiElement.scaled(2));
			m.Scale(GuiElement.scaled(0.6), GuiElement.scaled(0.6));
			ctx.Matrix = m;
			capi.Gui.Icons.DrawArrowRight(ctx, 2);
			// Clip/gradient extent matches the arrow icon's fixed internal geometry (rotated/scaled
			// space), not bounds.InnerWidth.
			ctx.Rectangle(GuiElement.scaled(5), 0, GuiElement.scaled(125 * fraction), GuiElement.scaled(100));
			ctx.Clip();
			LinearGradient gradient = new LinearGradient(0, 0, GuiElement.scaled(200), 0);
			gradient.AddColorStop(0, new Color(0, 0.4, 0, 1));
			gradient.AddColorStop(1, new Color(0.2, 0.6, 0.2, 1));
			ctx.SetSource(gradient);
			capi.Gui.Icons.DrawArrowRight(ctx, 0, false, false);
			gradient.Dispose();
			ctx.Restore();
		}

		// Order matches what actually blocks processing (power, then material, then water), so the
		// reported blocker matches the real cause.
		string GetPowerStatusText()
		{
			PanningMechanicalSluiceSpeedConfig cfg = PanningMechanicalSluiceSpeedConfig.Current ?? new PanningMechanicalSluiceSpeedConfig();
			if (trueSpeed <= cfg.ActivationThreshold)
			{
				return Lang.Get("enrichedpanning:mechanicalsluice-insufficient-power");
			}

			if (Inventory[1].Empty)
			{
				return Lang.Get("enrichedpanning:mechanicalsluice-no-material");
			}

			if (Inventory[0].Empty)
			{
				return Lang.Get("enrichedpanning:mechanicalsluice-no-water");
			}

			float t = GameMath.Clamp((trueSpeed - cfg.ActivationThreshold) / (cfg.FullSpeedReference - cfg.ActivationThreshold), 0f, 1f);
			float multiplier = cfg.MinMultiplier + t * (cfg.MaxMultiplier - cfg.MinMultiplier);
			return Lang.Get("enrichedpanning:mechanicalsluice-power-status", multiplier.ToString("0.00"));
		}

		string GetInfoText()
		{
			return GetPowerStatusText();
		}

		public void Update(float waterLitres, float waterCapacityLitres, float trueSpeed)
		{
			this.waterLitres = waterLitres;
			this.waterCapacityLitres = waterCapacityLitres;
			this.trueSpeed = trueSpeed;

			// Not gated on IsOpened() - toggleInventoryDialogClient calls Update() before TryOpen(), so
			// IsOpened() is still false here; gating on it would leave the gauge/text stuck on defaults.
			if (SingleComposer == null) return;

			SingleComposer.GetCustomDraw("waterGauge")?.Redraw();
			SingleComposer.GetRichtext("informationText")?.SetNewText(GetInfoText(), CairoFont.WhiteDetailText());
		}

		// Called every ~500ms while open, separate from Update() so the ticking progress bar doesn't
		// force the water gauge to redraw. Also refreshes trueSpeed since Update() only fires on
		// slot/water syncs, not when the network spins up.
		public void UpdateProgress(float chargeProgress, float trueSpeed)
		{
			this.chargeProgress = chargeProgress;
			this.trueSpeed = trueSpeed;

			if (SingleComposer == null) return;

			SingleComposer.GetCustomDraw("progressBar")?.Redraw();
			SingleComposer.GetRichtext("informationText")?.SetNewText(GetInfoText(), CairoFont.WhiteDetailText());
		}

		void SendInvPacket(object p)
		{
			capi.Network.SendBlockEntityPacket(BlockEntityPosition.X, BlockEntityPosition.Y, BlockEntityPosition.Z, p);
		}

		void OnTitleBarClose()
		{
			TryClose();
		}

		public override void OnGuiOpened()
		{
			base.OnGuiOpened();
			Inventory.SlotModified += OnInventorySlotModified;
		}

		public override void OnGuiClosed()
		{
			Inventory.SlotModified -= OnInventorySlotModified;
			SingleComposer.GetSlotGrid("inputSlot")?.OnGuiClosed(capi);
			SingleComposer.GetSlotGrid("outputSlots")?.OnGuiClosed(capi);
			base.OnGuiClosed();
		}

		void OnInventorySlotModified(int slotid)
		{
			capi.Event.EnqueueMainThreadTask(SetupDialog, "setupmechanicalsluicedlg");
		}
	}
}
