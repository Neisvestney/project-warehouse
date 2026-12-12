import {createContext} from "react";
import type {AuthFeatures, MeResponse} from "@/api/types.gen";

export interface AuthContextValue {
  user: Omit<MeResponse, "features"> | null;
  features: AuthFeatures | undefined;
  isLoading: boolean;
  isAuthenticated: boolean;
  login: (username: string, password: string) => Promise<void>;
  logout: () => Promise<void>;
  profileIsLoadError: boolean;
  profileLoadError: Error | null;
}

const AuthContext = createContext<AuthContextValue | null>(null);
export default AuthContext;
