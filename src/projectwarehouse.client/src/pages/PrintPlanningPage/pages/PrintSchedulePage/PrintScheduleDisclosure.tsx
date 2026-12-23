import {type ReactNode} from "react";
import {Box, Typography} from "@mui/material";

type Props = {
  summary: string;
  empty: string;
  urgent?: boolean;
  height?: string;
  children: ReactNode;
};

export default function PrintScheduleDisclosure({
  summary,
  empty,
  urgent,
  height = "min(14rem, 42dvh)",
  children,
}: Props) {
  return (
    <Box component="details">
      <Typography
        component="summary"
        variant="body2"
        color={summary ? (urgent ? "warning.main" : "inherit") : "text.secondary"}
        sx={{
          cursor: summary ? "pointer" : "default",
          fontWeight: summary ? 600 : 400,
          "details:not([open]) > &": {listStyle: summary ? undefined : "none"},
          "details[open] > &": {cursor: "pointer"},
        }}
        onClick={(event) => {
          if (!summary && !event.currentTarget.closest("details")?.open) event.preventDefault();
        }}
      >
        {summary || empty}
      </Typography>
      <Box sx={{blockSize: height, mt: 1, overflowY: "auto", overflowWrap: "anywhere"}}>
        {summary && children}
      </Box>
    </Box>
  );
}
