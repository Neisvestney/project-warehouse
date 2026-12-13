import {mdiPrinter3dNozzleOutline} from "@mdi/js";
import SvgIcon, {type SvgIconProps} from "@mui/material/SvgIcon";

export function Printer3dNozzleOutlinedIcon(props: SvgIconProps) {
  return (
    <SvgIcon {...props}>
      <path d={mdiPrinter3dNozzleOutline} />
    </SvgIcon>
  );
}
