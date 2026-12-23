import {createContext} from "react";
import type {SelectedNode} from "@/components/shared/nodePathUtils";

type CellScanTargets = Map<HTMLButtonElement, (node: SelectedNode) => void>;

const CellScanTargetsContext = createContext<CellScanTargets | null>(null);

export {CellScanTargetsContext, type CellScanTargets};
