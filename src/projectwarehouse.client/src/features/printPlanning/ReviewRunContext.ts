import {createContext} from "react";

export const ReviewRunContext = createContext<((id: string) => void) | null>(null);
