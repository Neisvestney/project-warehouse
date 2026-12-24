import {Stack} from "@mui/material";
import InfoRow from "@/components/InfoRow";
import UserChip from "@/components/shared/UserChip";
import type {DocumentStage, DocumentStageData} from "@/features/warehouse/documentStageActors";

type DocumentStageRowProps = {
  document: DocumentStageData;
  stage: DocumentStage;
  label: string;
  actor?: {userId?: string | null; userName: string};
  formatDate?: (date: string) => string;
  hideWhenEmpty?: boolean;
};

function formatLocalDate(date: string) {
  return new Date(date).toLocaleString("ru-RU");
}

function DocumentStageRow({
  document,
  stage,
  label,
  actor,
  formatDate = formatLocalDate,
  hideWhenEmpty,
}: DocumentStageRowProps) {
  const date = document[stage];
  if (!date) return hideWhenEmpty ? null : <InfoRow label={label} value="—" />;

  const formattedDate = formatDate(date);
  const stageActor = actor ?? document.stageActors?.find((entry) => entry.stage === stage);
  return (
    <InfoRow
      label={label}
      value={
        stageActor ? (
          <Stack direction="row" sx={{alignItems: "center", flexWrap: "wrap", gap: 1}}>
            <span>{formattedDate}</span>
            <UserChip userId={stageActor.userId} name={stageActor.userName} />
          </Stack>
        ) : (
          formattedDate
        )
      }
    />
  );
}

export default DocumentStageRow;
